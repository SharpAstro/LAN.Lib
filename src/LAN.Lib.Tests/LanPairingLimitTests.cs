using System;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using LAN.Lib;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using Xunit;

namespace LAN.Lib.Tests;

public sealed class LanPairingLimitTests : IDisposable
{
    private readonly FakeTimeProvider _time = new();
    private readonly LanDeviceKey _client = LanDeviceKey.Create();
    private readonly LanDeviceKey _node = LanDeviceKey.Create();
    private readonly LanDeviceKey _middle = LanDeviceKey.Create();
    private readonly string _folder = Path.Combine(Path.GetTempPath(), "lanlib-limit-" + Guid.NewGuid().ToString("N"));

    private string LimitFile => Path.Combine(_folder, "made", "pairing-codes.txt");

    public void Dispose()
    {
        if (Directory.Exists(_folder))
        {
            Directory.Delete(_folder, recursive: true);
        }
        _client.Dispose();
        _node.Dispose();
        _middle.Dispose();
    }

    /// <summary>
    /// Somebody in the middle has the client's key message, so they know the code it will show, and keeps it waiting. Then
    /// they ask the node until it gives out the same one, and break off each time it does not.
    /// </summary>
    [Fact]
    public void KeepingTheClientWaitingBuysFewTriesAtTheNode()
    {
        var limit = new LanPairingLimit(_time);

        var codes = CodesInFiveMinutes(() =>
        {
            var node = new LanPairingAnswerer(_node, limit);
            new LanPairingAsker(_middle, new LanPairingLimit(_time)).TryShowKey(node.Commitment, out var key, out _).ShouldBeTrue();
            var given = node.TryReveal(key, out var candidate, out var reveal, out var why);
            why.ShouldBe(given ? LanRefusal.None : LanRefusal.TooOften);
            (candidate is not null).ShouldBe(given);
            (reveal is not null).ShouldBe(given);
            return given;
        });

        codes.ShouldBe(10, "five in a row, and then one a minute");
    }

    /// <summary>
    /// The other way round: the node waits with its code on the screen, and the client is broken off until its own is the
    /// same. That takes an application that starts again by itself, which it must not. If it does, it is this few.
    /// </summary>
    [Fact]
    public void KeepingTheNodeWaitingBuysFewTriesAtTheClient()
    {
        var limit = new LanPairingLimit(_time);

        var codes = CodesInFiveMinutes(() =>
        {
            var middle = new LanPairingAnswerer(_middle, new LanPairingLimit(_time));
            var given = new LanPairingAsker(_client, limit).TryShowKey(middle.Commitment, out var key, out var why);
            why.ShouldBe(given ? LanRefusal.None : LanRefusal.TooOften);
            (key is not null).ShouldBe(given);
            return given;
        });

        codes.ShouldBe(10, "five in a row, and then one a minute");
    }

    [Fact]
    public void AMessageRefusedForNowIsTakenOnceThereIsACode()
    {
        var limit = new LanPairingLimit(_time);
        Taken(limit).ShouldBe(5);
        var node = new LanPairingAnswerer(_node, limit);
        var client = new LanPairingAsker(_client, limit);
        client.TryShowKey(node.Commitment, out _, out var why).ShouldBeFalse();
        why.ShouldBe(LanRefusal.TooOften);

        _time.Advance(LanPairingLimit.Pause);
        client.TryShowKey(node.Commitment, out var key, out _).ShouldBeTrue("it had shown nothing");
        node.TryReveal(key, out _, out _, out why).ShouldBeFalse("the client took the one there was");
        why.ShouldBe(LanRefusal.TooOften);

        _time.Advance(LanPairingLimit.Pause);
        node.TryReveal(key, out var atNode, out var reveal, out _).ShouldBeTrue("nor had this side");
        client.TryFinish(reveal, out var atClient, out _).ShouldBeTrue();
        atClient.Code.ShouldBe(atNode.Code);
    }

    /// <summary>Otherwise whoever sends rubbish would keep everybody else from pairing at no cost at all.</summary>
    [Fact]
    public void AMessageThatIsRefusedTakesNoCode()
    {
        var limit = new LanPairingLimit(_time);
        var node = new LanPairingAnswerer(_node, limit);
        var client = new LanPairingAsker(_client, limit);
        client.TryShowKey(node.Commitment.AsSpan(1), out _, out _).ShouldBeFalse("no commitment");
        client.TryShowKey(node.Commitment, out var key, out _).ShouldBeTrue("the first code");
        client.TryShowKey(node.Commitment, out _, out _).ShouldBeFalse("used already");
        var altered = (byte[])key.Clone();
        altered[^1] ^= 2;
        node.TryReveal(altered, out _, out _, out _).ShouldBeFalse("signed by nobody");
        node.TryReveal(key, out _, out _, out _).ShouldBeTrue("the second code");
        node.TryReveal(key, out _, out _, out _).ShouldBeFalse("used already");

        Taken(limit).ShouldBe(3);
    }

    [Fact]
    public void CodesNobodyTookDoNotAddUp()
    {
        var limit = new LanPairingLimit(_time);
        _time.Advance(TimeSpan.FromDays(1));
        Taken(limit).ShouldBe(5);

        _time.Advance(2 * LanPairingLimit.Pause);
        Taken(limit).ShouldBe(2);

        _time.Advance(TimeSpan.FromDays(1));
        Taken(limit).ShouldBe(5);
    }

    [Fact]
    public void AsksAtTheSameMomentGetNoMoreCodesBetweenThem()
    {
        // One limit has few codes to race for, so many of them, and every thread goes through them in the same order.
        const int Threads = 8;
        var limits = Enumerable.Range(0, 5000).Select(_ => new LanPairingLimit(_time)).ToArray();
        var taken = new int[limits.Length];
        using var start = new Barrier(Threads);
        var threads = Enumerable.Range(0, Threads).Select(_ => new Thread(() =>
        {
            start.SignalAndWait();
            for (var i = 0; i < limits.Length; i++)
            {
                if (limits[i].TryTake())
                {
                    Interlocked.Increment(ref taken[i]);
                }
            }
        })).ToArray();

        Array.ForEach(threads, thread => thread.Start());
        Array.ForEach(threads, thread => thread.Join());

        taken.Distinct().ShouldBe([5]);
    }

    /// <summary>A program that starts anew for each pairing: nothing is kept but the file.</summary>
    [Fact]
    public void AFileGoesOnWhereTheLastRunStopped()
    {
        bool TakenByANewRun() => new LanPairingLimit(_time, LimitFile).TryTake();

        Enumerable.Range(0, 20).Count(_ => TakenByANewRun()).ShouldBe(5);
        // For long after the first five are all back, had nobody taken one since.
        for (var pause = 1; pause <= 20; pause++)
        {
            _time.Advance(LanPairingLimit.Pause);
            TakenByANewRun().ShouldBeTrue($"the code after pause {pause}");
            TakenByANewRun().ShouldBeFalse($"a second one after pause {pause}");
        }

        _time.Advance(TimeSpan.FromDays(1));
        Enumerable.Range(0, 20).Count(_ => TakenByANewRun()).ShouldBe(5);
    }

    [Fact]
    public void BothSidesOfAPairingTakeTheirCodesFromTheFile()
    {
        var node = new LanPairingAnswerer(_node, new LanPairingLimit(_time, LimitFile));
        new LanPairingAsker(_client, new LanPairingLimit(_time, LimitFile)).TryShowKey(node.Commitment, out var key, out _).ShouldBeTrue();
        node.TryReveal(key, out _, out _, out _).ShouldBeTrue();

        Taken(new LanPairingLimit(_time, LimitFile)).ShouldBe(3);
    }

    /// <summary>The format is an application's file too (pilot had one before this), so it is fixed here.</summary>
    [Fact]
    public void TheFileHoldsWhenAllTheCodesAreBack()
    {
        var allBack = _time.GetUtcNow() + 2 * LanPairingLimit.Pause;
        var limit = new LanPairingLimit(_time, LimitFile);
        limit.TryTake().ShouldBeTrue();
        limit.TryTake().ShouldBeTrue();

        File.ReadAllText(LimitFile).ShouldBe(allBack.ToUnixTimeMilliseconds().ToString(CultureInfo.InvariantCulture));
    }

    [Theory]
    [InlineData("")]
    [InlineData("soon")]
    [InlineData("-1")]
    [InlineData("-9223372036854775808")]
    [InlineData("9223372036854775807")]
    [InlineData("99999999999999999999999999999999999999999999")]
    public void AFileThatHoldsNoTimeIsAllTheCodesBackAndTheNextWriteMendsIt(string text)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(LimitFile)!);
        File.WriteAllText(LimitFile, text);

        Taken(new LanPairingLimit(_time, LimitFile)).ShouldBe(5);
        Taken(new LanPairingLimit(_time, LimitFile)).ShouldBe(0);
    }

    /// <summary>
    /// With the clock set back, the file's time is too far ahead to be true. It must not stop every pairing until then, and
    /// a program that goes on running still knows what it gave out itself.
    /// </summary>
    [Fact]
    public void AClockSetBackStopsNoPairingAndGivesARunningProgramNoMoreCodes()
    {
        var running = new LanPairingLimit(_time, LimitFile);
        Taken(running).ShouldBe(5);

        _time.AdjustTime(_time.GetUtcNow() - TimeSpan.FromDays(1));

        Taken(running).ShouldBe(0);
        Taken(new LanPairingLimit(_time, LimitFile)).ShouldBe(5);
    }

    /// <summary>A folder where the file should be: the limit says so, and does not give out codes that it cannot count.</summary>
    [Fact]
    public void AFileThatCannotBeWrittenGivesOutNoCodeAndCostsNothing()
    {
        Directory.CreateDirectory(LimitFile);
        var limit = new LanPairingLimit(_time, LimitFile);
        var client = new LanPairingAsker(_client, limit);
        var node = new LanPairingAnswerer(_node, new LanPairingLimit(_time));
        Should.Throw<UnauthorizedAccessException>(() => client.TryShowKey(node.Commitment, out _, out _));

        Directory.Delete(LimitFile);
        client.TryShowKey(node.Commitment, out _, out _).ShouldBeTrue("it had shown nothing");
        Taken(limit).ShouldBe(4);
    }

    [Fact]
    public void ProgramsAtTheSameMomentGetNoMoreCodesBetweenThem()
    {
        // A limit each, as separate programs have: only the file is shared. They race for its last code.
        const int Programs = 4;
        const int Rounds = 100;
        var files = Enumerable.Range(0, Rounds).Select(i => Path.Combine(_folder, $"{i}.txt")).ToArray();
        foreach (var file in files)
        {
            var before = new LanPairingLimit(_time, file);
            Enumerable.Range(0, LanPairingLimit.InARow - 1).ShouldAllBe(_ => before.TryTake());
        }
        var taken = new int[Rounds];
        using var start = new Barrier(Programs);
        var threads = Enumerable.Range(0, Programs).Select(_ => new Thread(() =>
        {
            for (var i = 0; i < Rounds; i++)
            {
                var limit = new LanPairingLimit(_time, files[i]);
                start.SignalAndWait();
                if (limit.TryTake())
                {
                    Interlocked.Increment(ref taken[i]);
                }
            }
        })).ToArray();

        Array.ForEach(threads, thread => thread.Start());
        Array.ForEach(threads, thread => thread.Join());

        taken.Distinct().ShouldBe([1]);
    }

    /// <summary>One try a second, for as long as an application may keep a pairing open.</summary>
    private int CodesInFiveMinutes(Func<bool> tryOnce)
    {
        var codes = 0;
        for (var second = 0; second <= 300; second++)
        {
            codes += tryOnce() ? 1 : 0;
            _time.Advance(TimeSpan.FromSeconds(1));
        }
        return codes;
    }

    private static int Taken(LanPairingLimit limit) => Enumerable.Range(0, 20).Count(_ => limit.TryTake());
}

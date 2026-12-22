using System;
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

    public void Dispose()
    {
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

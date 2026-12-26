using System;
using System.Linq;
using System.Threading;
using LAN.Lib;
using Shouldly;
using Xunit;

namespace LAN.Lib.Tests;

public class LanCodeEntryTests
{
    [Theory]
    [InlineData("012345")]
    [InlineData("012 345")]
    [InlineData(" 012-345\r\n")]
    [InlineData("0 1-2 3-4 5")]
    [InlineData("012\u00A0345")]
    public void TheRightCodeIsTakenHoweverItIsSpaced(string typed)
    {
        new LanCodeEntry("012345").TryEnter(typed, out var triesLeft).ShouldBeTrue();
        triesLeft.ShouldBe(3);
    }

    /// <summary>A person who left a digit out has not guessed.</summary>
    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData(" - ")]
    [InlineData("12345")]
    [InlineData("0012345")]
    [InlineData("012345 0")]
    [InlineData("O12345")]
    [InlineData("+12345")]
    [InlineData("012.345")]
    [InlineData("\uFF10\uFF11\uFF12\uFF13\uFF14\uFF15")]
    [InlineData("\u0660\u0661\u0662\u0663\u0664\u0665")]
    public void WhatIsNotSixDigitsIsNoTry(string? typed)
    {
        var entry = new LanCodeEntry("012345", tries: 1);

        entry.TryEnter(typed, out var triesLeft).ShouldBeFalse();
        triesLeft.ShouldBe(1);
        entry.TryEnter("012345", out _).ShouldBeTrue();
    }

    [Fact]
    public void AWrongCodeCostsATryAndTheLastOneStillCounts()
    {
        var entry = new LanCodeEntry("012345");

        entry.TryEnter("112345", out var triesLeft).ShouldBeFalse("the first digit");
        triesLeft.ShouldBe(2);
        entry.TryEnter("012346", out triesLeft).ShouldBeFalse("the last digit");
        triesLeft.ShouldBe(1);
        entry.TryEnter("012345", out triesLeft).ShouldBeTrue();
        triesLeft.ShouldBe(1);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(3)]
    [InlineData(5)]
    public void WithNoTriesLeftTheRightCodeIsRefusedToo(int tries)
    {
        var entry = new LanCodeEntry("012345", tries);
        for (var left = tries - 1; left >= 0; left--)
        {
            entry.TryEnter("543210", out var triesLeft).ShouldBeFalse();
            triesLeft.ShouldBe(left);
        }

        foreach (var typed in new[] { "012345", "543210", "", "012 345" })
        {
            entry.TryEnter(typed, out var triesLeft).ShouldBeFalse(typed);
            triesLeft.ShouldBe(0);
        }
    }

    [Fact]
    public void CodesTypedAtTheSameMomentCostATryEach()
    {
        // As many tries as there are threads, so each gets a number of its own, and many entries, since one is over at once.
        const int Threads = 8;
        var entries = Enumerable.Range(0, 5000).Select(_ => new LanCodeEntry("012345", Threads)).ToArray();
        var seen = new int[entries.Length];
        using var start = new Barrier(Threads);
        var threads = Enumerable.Range(0, Threads).Select(_ => new Thread(() =>
        {
            start.SignalAndWait();
            for (var i = 0; i < entries.Length; i++)
            {
                entries[i].TryEnter("543210", out var triesLeft);
                Interlocked.Add(ref seen[i], 1 << triesLeft);
            }
        })).ToArray();

        Array.ForEach(threads, thread => thread.Start());
        Array.ForEach(threads, thread => thread.Join());

        seen.Distinct().ShouldBe([0xFF]);
        entries.Count(entry => entry.TryEnter("012345", out _)).ShouldBe(0);
    }

    [Theory]
    [InlineData("")]
    [InlineData("12345")]
    [InlineData("1234567")]
    [InlineData("12345a")]
    public void WhatIsNoCodeCannotBeWaitedFor(string code) => Should.Throw<ArgumentException>(() => new LanCodeEntry(code));

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public void ThereIsAtLeastOneTry(int tries) => Should.Throw<ArgumentOutOfRangeException>(() => new LanCodeEntry("012345", tries));
}

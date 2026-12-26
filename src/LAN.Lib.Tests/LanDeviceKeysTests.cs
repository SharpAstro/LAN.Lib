using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using LAN.Lib;
using Shouldly;
using Xunit;

namespace LAN.Lib.Tests;

/// <summary>A machine's own key: made once, kept, and never replaced without a word, as every machine it was paired with knows it by this key alone.</summary>
public sealed class LanDeviceKeysTests : IDisposable
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly string _folder = Path.Combine(Path.GetTempPath(), "lan-lib-keys-" + Guid.NewGuid().ToString("N")[..8]);

    public void Dispose()
    {
        if (Directory.Exists(_folder))
        {
            Directory.Delete(_folder, recursive: true);
        }
    }

    /// <summary>A place that keeps, loses or refuses as the test says.</summary>
    private sealed class Store : ILanKeyStore
    {
        public string? Kept { get; set; }

        public Exception? Refuses { get; init; }

        public bool Forgets { get; init; }

        public string Where => "the test's store";

        /// <summary>What another program does right after this one has looked.</summary>
        public Action? AfterAsked { get; set; }

        public string? Get()
        {
            var there = Kept;
            var after = AfterAsked;
            AfterAsked = null;
            after?.Invoke();
            return there;
        }

        public void Set(string key)
        {
            if (Refuses is { } refusal)
            {
                throw refusal;
            }
            Kept = Forgets ? null : key;
        }
    }

    private LanDeviceKeys Over(Store store) => new LanDeviceKeys(_folder, store);

    [Fact]
    public async Task AKeyIsMadeForTheFirstPairingAndIsTheSameFromThenOn()
    {
        var store = new Store();
        Over(store).Read().ShouldBeNull("a machine that was never paired has none");

        var made = await Over(store).ReadOrMakeAsync(Ct);

        Over(store).Read().ShouldNotBeNull().Public.ShouldBe(made.Public);
        (await Over(store).ReadOrMakeAsync(Ct)).Public.ShouldBe(made.Public);
        var note = File.ReadAllText(Over(store).NotePath);
        note.ShouldContain(made.Public.ToString());
        note.ShouldNotContain(store.Kept.ShouldNotBeNull(), Case.Insensitive, "the note is not a second copy of the secret");
        Directory.GetFiles(_folder).ShouldBe([Over(store).NotePath], "nothing is left of making it");
    }

    [Fact]
    public async Task TwoProgramsThatPairForTheFirstTimeAtOnceHaveOneKey()
    {
        var store = new Store();

        var keys = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => Task.Run(() => Over(store).ReadOrMakeAsync(Ct), Ct)));

        keys.Select(k => k.Public).Distinct().ShouldHaveSingleItem();
    }

    [Fact]
    public async Task OneThatLooksWhileAnotherProgramMakesTheKeyIsNotToldThatItIsGone()
    {
        var store = new Store();
        LanDeviceKey? made = null;
        void Another() => made = Over(store).ReadOrMakeAsync(Ct).GetAwaiter().GetResult();

        store.AfterAsked = Another;
        Over(store).Read().ShouldBeNull("it was not there yet as this one looked");
        File.Exists(Over(store).NotePath).ShouldBeTrue();

        (store.Kept, made) = (null, null);
        File.Delete(Over(store).NotePath);
        store.AfterAsked = Another;
        (await Over(store).ReadOrMakeAsync(Ct)).Public.ShouldBe(made.ShouldNotBeNull().Public);
    }

    [Fact]
    public async Task AKeyThatIsGoneIsNotReplacedByItselfAndThePersonIsToldWhatToDo()
    {
        var store = new Store();
        await Over(store).ReadOrMakeAsync(Ct);
        store.Kept = null;

        var gone = Should.Throw<LanDeviceKeyException>(() => Over(store).Read());
        await Should.ThrowAsync<LanDeviceKeyException>(() => Over(store).ReadOrMakeAsync(Ct));

        gone.Message.ShouldContain("not in the test's store any more");
        gone.Message.ShouldContain($"delete {Over(store).NotePath}");
        store.Kept.ShouldBeNull();
        // The person did so: a new one is made.
        File.Delete(Over(store).NotePath);
        (await Over(store).ReadOrMakeAsync(Ct)).ShouldNotBeNull();
    }

    [Fact]
    public async Task WhatIsNoKeyIsNotReplacedByItselfEither()
    {
        var store = new Store { Kept = "not a key" };

        (await Should.ThrowAsync<LanDeviceKeyException>(() => Over(store).ReadOrMakeAsync(Ct))).Message.ShouldContain("none that this version can read");

        store.Kept.ShouldBe("not a key");
    }

    [Fact]
    public async Task AKeyThatCannotBeKeptIsNoKey()
    {
        (await Should.ThrowAsync<LanDeviceKeyException>(() => Over(new Store { Forgets = true }).ReadOrMakeAsync(Ct))).Message.ShouldContain("did not keep");
        (await Should.ThrowAsync<LanDeviceKeyException>(() => Over(new Store { Refuses = new UnauthorizedAccessException("no") }).ReadOrMakeAsync(Ct))).Message.ShouldContain("cannot be kept");

        File.Exists(Over(new Store()).NotePath).ShouldBeFalse();
    }

    [Fact]
    public async Task AKeyThatWasKeptWithoutItsNoteIsNotedWhenItIsRead()
    {
        var store = new Store();
        await Over(store).ReadOrMakeAsync(Ct);
        File.Delete(Over(store).NotePath);

        Over(store).Read().ShouldNotBeNull();

        File.Exists(Over(store).NotePath).ShouldBeTrue();
    }
}

using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using LAN.Lib;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using Xunit;

namespace LAN.Lib.Tests;

/// <summary>An application that keeps its grants with its own serializer, as tianwen's node does, must not lose one that is
/// to a key, nor the tokens beside it.</summary>
public class LanPeerKeyJsonTests
{
    [Fact]
    public async Task GrantsKeptWithTheApplicationsOwnSerializerComeBackWhole()
    {
        var ct = TestContext.Current.CancellationToken;
        var store = new JsonStore();
        using var laptop = LanDeviceKey.Create();
        using var grants = new LanGrants(store, new FakeTimeProvider(new DateTimeOffset(2026, 12, 22, 9, 30, 0, TimeSpan.Zero)));
        var token = await grants.GrantAsync("Tablet", ct);
        await grants.GrantAsync("Laptop", laptop.Public, ct);

        using var reloaded = new LanGrants(store, new FakeTimeProvider());
        await reloaded.LoadAsync(ct);

        reloaded.All.ShouldBe(grants.All);
        reloaded.TryFind(laptop.Public, out var found).ShouldBeTrue();
        found.Label.ShouldBe("Laptop");
        reloaded.TryVerify(token.Token, out _).ShouldBeTrue("a token given before the pairing");
        store.Json.ShouldContain($"\"peerKey\": \"{laptop.Public}\"", customMessage: "the text LanGrantFile writes");
    }

    /// <summary>What a node of 3.0 saved.</summary>
    [Fact]
    public async Task AGrantFromBeforeThereWereKeysReads()
    {
        var store = new JsonStore { Json = """[{ "id": "1", "label": "Tablet", "grantedAt": "2026-08-18T09:30:00+00:00", "tokenHash": "ab" }]""" };

        var grant = (await store.LoadAsync(TestContext.Current.CancellationToken)).ShouldHaveSingleItem();

        grant.Label.ShouldBe("Tablet");
        grant.PeerKey.ShouldBeNull();
    }

    [Theory]
    [InlineData("\"\"")]
    [InlineData("\"p384.AAAA\"")]
    [InlineData("\"p999.AAAA\"")]
    [InlineData("7")]
    [InlineData("{}")]
    public void WhatIsNoKeyIsSaidAndNotReadAsNoKey(string json) =>
        Should.Throw<JsonException>(() => JsonSerializer.Deserialize($$"""[{ "id": "1", "label": "Laptop", "grantedAt": "2026-12-22T09:30:00+00:00", "tokenHash": "", "peerKey": {{json}} }]""", GrantJson.Default.LanGrantArray))
            .Path.ShouldBe("$[0].peerKey");

    /// <summary>A key has one text in JSON as well.</summary>
    [Fact]
    public void AKeySpelledAnotherWayIsSaidToo()
    {
        using var laptop = LanDeviceKey.Create();
        var text = laptop.Public.ToString();

        Read(text).ShouldBe(laptop.Public);
        foreach (var other in LanDeviceKeyTests.OtherSpellings(text))
        {
            Should.Throw<JsonException>(() => Read(other), other).Path.ShouldBe("$[0].peerKey");
        }

        static LanPeerKey? Read(string key) =>
            JsonSerializer.Deserialize($$"""[{ "id": "1", "label": "Laptop", "grantedAt": "2026-12-22T09:30:00+00:00", "tokenHash": "", "peerKey": "{{JsonEncodedText.Encode(key)}}" }]""", GrantJson.Default.LanGrantArray)
                .ShouldNotBeNull().ShouldHaveSingleItem().PeerKey;
    }

    /// <summary>The store tianwen's node has: a source-generated context, and no setting for the key.</summary>
    private sealed class JsonStore : ILanGrantStore
    {
        public string Json { get; set; } = "[]";

        public ValueTask<IReadOnlyList<LanGrant>> LoadAsync(CancellationToken cancellationToken) =>
            ValueTask.FromResult<IReadOnlyList<LanGrant>>(JsonSerializer.Deserialize(Json, GrantJson.Default.LanGrantArray) ?? []);

        public ValueTask SaveAsync(IReadOnlyList<LanGrant> grants, CancellationToken cancellationToken)
        {
            Json = JsonSerializer.Serialize([.. grants], GrantJson.Default.LanGrantArray);
            return ValueTask.CompletedTask;
        }
    }
}

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, WriteIndented = true)]
[JsonSerializable(typeof(LanGrant[]))]
internal sealed partial class GrantJson : JsonSerializerContext;

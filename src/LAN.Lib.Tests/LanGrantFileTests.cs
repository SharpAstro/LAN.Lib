using System;
using System.IO;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using LAN.Lib;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using Xunit;

namespace LAN.Lib.Tests;

public sealed class LanGrantFileTests : IDisposable
{
    private readonly string _folder = Path.Combine(Path.GetTempPath(), "lgf-" + Guid.NewGuid().ToString("N")[..8]);

    public void Dispose()
    {
        if (Directory.Exists(_folder))
        {
            Directory.Delete(_folder, recursive: true);
        }
    }

    [Fact]
    public async Task AMissingFileIsNoGrants()
    {
        var file = new LanGrantFile(Path.Combine(_folder, "grants.json"));

        (await file.LoadAsync(CancellationToken.None)).ShouldBeEmpty();
    }

    [Fact]
    public async Task GrantsSavedAreTheGrantsLoadedAndATokenStillVerifiesAfterAReload()
    {
        var path = Path.Combine(_folder, "nested", "grants.json");
        var time = new FakeTimeProvider(new DateTimeOffset(2026, 10, 20, 9, 30, 0, TimeSpan.Zero));
        using var grants = new LanGrants(new LanGrantFile(path), time);
        var issued = await grants.GrantAsync("desktop/pilot-gui", CancellationToken.None);

        File.Exists(path).ShouldBeTrue();
        File.Exists(path + ".tmp").ShouldBeFalse();
        File.ReadAllText(path).ShouldNotContain(issued.Token);

        using var reloaded = new LanGrants(new LanGrantFile(path), time);
        await reloaded.LoadAsync(CancellationToken.None);
        reloaded.All.ShouldHaveSingleItem().ShouldBe(issued.Grant);
        reloaded.TryVerify(issued.Token, out var grant).ShouldBeTrue();
        grant.ShouldBe(issued.Grant);
    }

    [Fact]
    public async Task ReadsTheFileTheNodesAlreadyWrote()
    {
        Directory.CreateDirectory(_folder);
        var path = Path.Combine(_folder, "grants.json");
        // As pilot's FileGrantStore and tianwen's NodeAccessJsonContext (camelCase, indented) wrote it.
        File.WriteAllText(path, """
            [
              {
                "id": "0192f0c4a1b27c3e8d9f00112233aabb",
                "label": "laptop/pilot-gui",
                "grantedAt": "2026-10-19T08:15:00+00:00",
                "tokenHash": "9f86d081884c7d659a2feaa0c55ad015a3bf4f1b2b0b822cd15d6c15b0f00a08"
              }
            ]
            """);

        var grant = (await new LanGrantFile(path).LoadAsync(CancellationToken.None)).ShouldHaveSingleItem();

        grant.ShouldBe(new LanGrant("0192f0c4a1b27c3e8d9f00112233aabb", "laptop/pilot-gui",
            new DateTimeOffset(2026, 10, 19, 8, 15, 0, TimeSpan.Zero), "9f86d081884c7d659a2feaa0c55ad015a3bf4f1b2b0b822cd15d6c15b0f00a08"));
    }

    [Fact]
    public async Task AGrantToAKeyComesBackWithItsKey()
    {
        var path = Path.Combine(_folder, "grants.json");
        using var laptop = LanDeviceKey.Create();
        using var grants = new LanGrants(new LanGrantFile(path), new FakeTimeProvider(new DateTimeOffset(2026, 12, 22, 9, 30, 0, TimeSpan.Zero)));
        await grants.GrantAsync("Tablet", CancellationToken.None);
        await grants.GrantAsync("Laptop", laptop.Public, CancellationToken.None);

        using var reloaded = new LanGrants(new LanGrantFile(path), new FakeTimeProvider());
        await reloaded.LoadAsync(CancellationToken.None);

        reloaded.All.ShouldBe(grants.All);
        reloaded.TryFind(laptop.Public, out var found).ShouldBeTrue();
        found.Label.ShouldBe("Laptop");
    }

    /// <summary>An application's own serializer writes <c>"peerKey": null</c> for a grant to a token.</summary>
    [Fact]
    public async Task ANullKeyIsNoKey()
    {
        Directory.CreateDirectory(_folder);
        var path = Path.Combine(_folder, "grants.json");
        File.WriteAllText(path, """[{ "id": "1", "label": "Tablet", "grantedAt": "2026-12-22T09:30:00+00:00", "tokenHash": "ab", "peerKey": null }]""");

        var grant = (await new LanGrantFile(path).LoadAsync(TestContext.Current.CancellationToken)).ShouldHaveSingleItem();

        grant.Label.ShouldBe("Tablet");
        grant.PeerKey.ShouldBeNull();
    }

    /// <summary>Where a grant is to a token, an application's own serializer writes a null for the key.</summary>
    [Fact]
    public async Task ReadsWhatAnApplicationsOwnSerializerWrote()
    {
        Directory.CreateDirectory(_folder);
        var path = Path.Combine(_folder, "grants.json");
        using var laptop = LanDeviceKey.Create();
        LanGrant[] grants =
        [
            new LanGrant("1", "Tablet", new DateTimeOffset(2026, 12, 22, 9, 30, 0, TimeSpan.Zero), "ab"),
            new LanGrant("2", "Laptop", new DateTimeOffset(2026, 12, 22, 9, 31, 0, TimeSpan.Zero), "") { PeerKey = laptop.Public },
        ];
        var json = JsonSerializer.Serialize(grants, GrantJson.Default.LanGrantArray);
        json.ShouldContain("\"peerKey\": null");
        File.WriteAllText(path, json);

        (await new LanGrantFile(path).LoadAsync(CancellationToken.None)).ShouldBe(grants);
    }

    [Fact]
    public async Task AKeyItCannotReadIsSaidAndNotDropped()
    {
        Directory.CreateDirectory(_folder);
        var path = Path.Combine(_folder, "grants.json");
        File.WriteAllText(path, """[{ "id": "1", "label": "Laptop", "grantedAt": "2026-12-22T09:30:00+00:00", "tokenHash": "", "peerKey": "x25519.AAAA" }]""");

        var thrown = await Should.ThrowAsync<FormatException>(async () => await new LanGrantFile(path).LoadAsync(CancellationToken.None));

        thrown.Message.ShouldContain("Laptop");
    }

    /// <summary>
    /// A program that writes the file in place holds it open, and a load reads it all the same. With
    /// <see cref="FileOptions.DeleteOnClose"/> Windows opens that handle with delete access, so a load must share delete
    /// too. Only Windows refuses a load here: on Linux both cases pass whatever the load shares, and CI runs there.
    /// </summary>
    [Theory]
    [InlineData(FileOptions.None)]
    [InlineData(FileOptions.DeleteOnClose)]
    public async Task AFileThatAProgramHasOpenToWriteIsRead(FileOptions options)
    {
        Directory.CreateDirectory(_folder);
        var path = Path.Combine(_folder, "grants.json");
        File.WriteAllText(path, """[{ "id": "1", "label": "Tablet", "grantedAt": "2026-12-22T09:30:00+00:00", "tokenHash": "ab" }]""");
        using var writer = new FileStream(path, FileMode.Open, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete, 1, options);

        var grant = (await new LanGrantFile(path).LoadAsync(TestContext.Current.CancellationToken)).ShouldHaveSingleItem();

        grant.Label.ShouldBe("Tablet");
    }

    /// <summary>An empty file is what <c>File.WriteAllText</c> leaves between its truncate and its write.</summary>
    [Theory]
    [InlineData("""[{ "id": "1", "label": "Tablet", "grantedAt": "2026-12-22T09:30:00+00:00", "tokenHash": "ab" }, { "id": "2", "la""")]
    [InlineData("")]
    public async Task AFileCaughtHalfWrittenIsSaidAndNotReadAsNoGrants(string half)
    {
        Directory.CreateDirectory(_folder);
        var path = Path.Combine(_folder, "grants.json");
        File.WriteAllText(path, half);

        // A JsonException or one derived from it: the parser throws its own JsonReaderException.
        await Should.ThrowAsync<JsonException>(async () => await new LanGrantFile(path).LoadAsync(TestContext.Current.CancellationToken));
    }
}

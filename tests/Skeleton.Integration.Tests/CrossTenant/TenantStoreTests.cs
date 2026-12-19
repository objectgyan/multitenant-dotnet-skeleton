using System.Diagnostics.CodeAnalysis;
using System.Text;
using Azure;
using Azure.Core;
using Azure.Security.KeyVault.Secrets;
using Azure.Storage.Blobs;
using Skeleton.Core.Tenancy;
using Skeleton.Infrastructure.Storage;
using Microsoft.Extensions.Caching.Memory;
using Testcontainers.Azurite;

namespace Skeleton.Integration.Tests.CrossTenant;

public sealed class AzuriteFixture : IAsyncLifetime
{
    public const string Image = "mcr.microsoft.com/azure-storage/azurite:3.37.0";

    private readonly AzuriteContainer _container = new AzuriteBuilder(Image).WithCommand("--skipApiVersionCheck").Build();

    public BlobServiceClient Blobs { get; private set; } = null!;

    public string ConnectionString => _container.GetConnectionString();

    public async ValueTask InitializeAsync()
    {
        await _container.StartAsync();
        Blobs = new BlobServiceClient(ConnectionString);
    }

    public ValueTask DisposeAsync() => _container.DisposeAsync();
}

// Cross-tenant suite: the file, secret and cache checkpoints. One Blob container per tenant, Key
// Vault secrets named per tenant, and cache keys that always carry the tenant.
[Trait("Category", TestApi.CrossTenant)]
public sealed class TenantStoreTests(AzuriteFixture azurite) : IClassFixture<AzuriteFixture>
{
    private static readonly TenantContext Northside = new(TenantId.Parse("shop-northside"));
    private static readonly TenantContext Harbour = new(TenantId.Parse("shop-harbour"));

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    // Blob storage

    [Fact]
    public async Task Each_tenant_has_its_own_container_and_cant_read_another_tenants_files()
    {
        var store = new BlobTenantFileStore(azurite.Blobs);

        await store.WriteAsync(Northside, "bookings/booking-1.txt", Text("Northside booking"), Ct);

        await using (var read = await store.OpenReadAsync(Northside, "bookings/booking-1.txt", Ct))
        {
            new StreamReader(read!).ReadToEnd().ShouldBe("Northside booking");
        }

        (await store.OpenReadAsync(Harbour, "bookings/booking-1.txt", Ct)).ShouldBeNull();
        azurite.Blobs.GetBlobContainerClient("tenant-shop-northside").Exists(Ct).Value.ShouldBeTrue();
    }

    [Theory]
    [InlineData("../tenant-shop-harbour/bookings/booking-1.txt")]
    [InlineData("/bookings/booking-1.txt")]
    [InlineData("bookings//booking-1.txt")]
    [InlineData("bookings/./booking-1.txt")]
    [InlineData("bookings\\booking-1.txt")]
    [InlineData("")]
    public async Task A_path_cant_leave_the_tenants_container(string path)
    {
        var store = new BlobTenantFileStore(azurite.Blobs);

        await Should.ThrowAsync<ArgumentException>(() => store.WriteAsync(Northside, path, Text("x"), Ct));
        await Should.ThrowAsync<ArgumentException>(() => store.OpenReadAsync(Northside, path, Ct));
    }

    // Key Vault

    [Fact]
    public async Task Secrets_are_named_per_tenant_and_read_only_for_the_current_tenant()
    {
        var vault = new FakeSecretClient(new Dictionary<string, string> { ["tenant-shop-northside--booking-api-key"] = "northside-secret" });
        var secrets = new KeyVaultTenantSecrets(vault);

        (await secrets.GetAsync(Northside, "booking-api-key", Ct)).ShouldBe("northside-secret");
        (await secrets.GetAsync(Harbour, "booking-api-key", Ct)).ShouldBeNull();
        vault.Requested.ShouldBe(["tenant-shop-northside--booking-api-key", "tenant-shop-harbour--booking-api-key"]);
    }

    [Theory]
    [InlineData("Booking")]
    [InlineData("booking--key")]
    [InlineData("../tenant-shop-harbour--booking")]
    [InlineData("")]
    public async Task A_secret_name_cant_reach_another_tenants_secret(string name)
    {
        var vault = new FakeSecretClient([]);

        await Should.ThrowAsync<ArgumentException>(() => new KeyVaultTenantSecrets(vault).GetAsync(Northside, name, Ct));
        vault.Requested.ShouldBeEmpty();
    }

    // Cache

    [Fact]
    public async Task Cache_keys_include_the_tenant()
    {
        using var memory = new MemoryCache(new MemoryCacheOptions());
        var cache = new MemoryTenantCache(memory);

        await cache.GetOrCreateAsync(Northside, "profile", _ => Task.FromResult("northside"), TimeSpan.FromMinutes(5), Ct);
        var harbour = await cache.GetOrCreateAsync(Harbour, "profile", _ => Task.FromResult("harbour"), TimeSpan.FromMinutes(5), Ct);

        harbour.ShouldBe("harbour");
        memory.Get<string>("tenant:shop-northside:profile").ShouldBe("northside");
        memory.TryGetValue("profile", out _).ShouldBeFalse();

        cache.Remove(Northside, "profile");
        memory.TryGetValue("tenant:shop-northside:profile", out _).ShouldBeFalse();
        memory.Get<string>("tenant:shop-harbour:profile").ShouldBe("harbour");
    }

    private static MemoryStream Text(string text) => new(Encoding.UTF8.GetBytes(text));

    private sealed class FakeSecretClient(Dictionary<string, string> secrets) : SecretClient
    {
        public List<string> Requested { get; } = [];

        public override Task<Response<KeyVaultSecret>> GetSecretAsync(string name, string? version = null, CancellationToken cancellationToken = default)
        {
            Requested.Add(name);
            return secrets.TryGetValue(name, out var value)
                ? Task.FromResult(Response.FromValue(new KeyVaultSecret(name, value), new FakeResponse()))
                : throw new RequestFailedException(404, "Secret not found");
        }
    }

    private sealed class FakeResponse : Response
    {
        public override int Status => 200;

        public override string ReasonPhrase => "OK";

        public override Stream? ContentStream { get; set; }

        public override string ClientRequestId { get; set; } = "";

        public override void Dispose()
        {
        }

        protected override bool ContainsHeader(string name) => false;

        protected override IEnumerable<HttpHeader> EnumerateHeaders() => [];

        protected override bool TryGetHeader(string name, [NotNullWhen(true)] out string? value)
        {
            value = null;
            return false;
        }

        protected override bool TryGetHeaderValues(string name, [NotNullWhen(true)] out IEnumerable<string>? values)
        {
            values = null;
            return false;
        }
    }
}

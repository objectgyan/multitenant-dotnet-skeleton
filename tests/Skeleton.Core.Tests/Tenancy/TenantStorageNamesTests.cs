using Skeleton.Core.Tenancy;

namespace Skeleton.Core.Tests.Tenancy;

public sealed class TenantStorageNamesTests
{
    private static readonly TenantContext Northside = new(TenantId.Parse("shop-northside"));

    [Fact]
    public void Names_come_from_the_tenant_context()
    {
        TenantStorageNames.Container(Northside).ShouldBe("tenant-shop-northside");
        TenantStorageNames.Secret(Northside, "booking-api-key").ShouldBe("tenant-shop-northside--booking-api-key");
        TenantStorageNames.CacheKey(Northside, "profile").ShouldBe("tenant:shop-northside:profile");
    }

    [Theory]
    [InlineData("bookings/booking-1.json")]
    [InlineData("a/b/c.json")]
    [InlineData("file_v2-final.txt")]
    public void Accepts_paths_inside_the_container(string path) => TenantStorageNames.BlobPath(path).ShouldBe(path);

    [Theory]
    [InlineData("../other/file.txt")]
    [InlineData("a/../../b")]
    [InlineData("/abs.txt")]
    [InlineData("trailing/")]
    [InlineData("a//b")]
    [InlineData("a/./b")]
    [InlineData("a\\b")]
    [InlineData("spaces are bad")]
    [InlineData("")]
    public void Refuses_paths_that_could_leave_the_container(string path) =>
        Should.Throw<ArgumentException>(() => TenantStorageNames.BlobPath(path));

    [Theory]
    [InlineData("Booking")]
    [InlineData("booking--key")]
    [InlineData("-booking")]
    [InlineData("booking_key")]
    [InlineData("")]
    public void Refuses_secret_names_that_could_be_confused_with_another_tenants(string name) =>
        Should.Throw<ArgumentException>(() => TenantStorageNames.Secret(Northside, name));

    [Fact]
    public void Refuses_an_empty_cache_key() =>
        Should.Throw<ArgumentException>(() => TenantStorageNames.CacheKey(Northside, ""));
}

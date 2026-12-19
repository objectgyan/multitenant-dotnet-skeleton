using Skeleton.Core.Idempotency;

namespace Skeleton.Core.Tests.Idempotency;

public sealed class IdempotencyKeyTests
{
    [Theory]
    [InlineData("order-0001")]
    [InlineData("3f1c0d5e-8a42-4f7e-9b1d-2c6a7e9f0a11")]
    [InlineData("client:retry.1_a")]
    public void A_key_is_8_to_128_safe_characters(string key)
    {
        IdempotencyKey.IsValid(key).ShouldBeTrue();
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("short")]
    [InlineData("has space")]
    [InlineData("tenant/shop-harbour")]
    [InlineData("line\nbreak-key")]
    public void Anything_else_is_refused(string? key)
    {
        IdempotencyKey.IsValid(key).ShouldBeFalse();
        IdempotencyKey.IsValid(new string('k', 129)).ShouldBeFalse();
    }

    [Fact]
    public void The_fingerprint_changes_with_the_body_or_the_target()
    {
        var first = IdempotencyKey.Fingerprint("POST", "/v1/chat/sessions/a/messages", "My chain slips");

        IdempotencyKey.Fingerprint("POST", "/v1/chat/sessions/a/messages", "My chain slips").ShouldBe(first);
        IdempotencyKey.Fingerprint("POST", "/v1/chat/sessions/a/messages", "My chain slips!").ShouldNotBe(first);
        IdempotencyKey.Fingerprint("POST", "/v1/chat/sessions/b/messages", "My chain slips").ShouldNotBe(first);
    }
}

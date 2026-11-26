using System;
using System.Text;

namespace Eolent.ReferenceIdp.Claims.Tests;

public sealed class RequestSignatureTests
{
    private static readonly DateTimeOffset Now = new(2026, 11, 26, 12, 0, 0, TimeSpan.Zero);
    private static readonly byte[] Body = Encoding.UTF8.GetBytes("{\"function\":\"function/preaccesstoken\"}");

    private static string Header(string key, DateTimeOffset at, byte[]? body = null) => $"t={at.ToUnixTimeSeconds()},v1={RequestSignature.Sign(key, at.ToUnixTimeSeconds(), body ?? Body)}";

    [Fact]
    public void A_fresh_call_signed_with_the_key_is_valid()
    {
        Assert.True(RequestSignature.IsValid("key", Header("key", Now), Body, Now));
    }

    [Fact]
    public void A_call_signed_with_another_key_is_refused()
    {
        Assert.False(RequestSignature.IsValid("key", Header("other", Now), Body, Now));
    }

    [Fact]
    public void A_changed_body_is_refused()
    {
        Assert.False(RequestSignature.IsValid("key", Header("key", Now), Encoding.UTF8.GetBytes("{}"), Now));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("garbage")]
    [InlineData("t=abc,v1=00")]
    [InlineData("t=1")]
    [InlineData("v1=00")]
    public void A_missing_or_malformed_header_is_refused(string? header)
    {
        Assert.False(RequestSignature.IsValid("key", header, Body, Now));
    }

    [Fact]
    public void A_stale_signature_is_refused_even_though_it_is_correct()
    {
        Assert.False(RequestSignature.IsValid("key", Header("key", Now.AddMinutes(-6)), Body, Now));
        Assert.True(RequestSignature.IsValid("key", Header("key", Now.AddMinutes(-4)), Body, Now));
    }

    [Fact]
    public void A_signature_from_the_future_is_refused_beyond_the_tolerance()
    {
        Assert.False(RequestSignature.IsValid("key", Header("key", Now.AddMinutes(6)), Body, Now));
    }

    [Fact]
    public void The_hex_may_be_upper_case()
    {
        var at = Now.ToUnixTimeSeconds();
        Assert.True(RequestSignature.IsValid("key", $"t={at},v1={RequestSignature.Sign("key", at, Body).ToUpperInvariant()}", Body, Now));
    }
}

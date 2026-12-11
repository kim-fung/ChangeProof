using System.Security.Cryptography;
using System.Text.Json;
using ChangeProof.Core;
using Xunit;

namespace ChangeProof.Review.Tests;

public class IntegrityTests
{
    [Fact]
    public void HeldSealDetectsChangedDeletedReorderedEventsAndNonEventTampering()
    {
        var r = new SessionReceipt { Events = [new() { Message = "α\n😀" }, new() { Message = "b", ExitCode = 0 }] };
        var seal = ReceiptIntegrity.Seal(r);
        var saved = JsonSerializer.Deserialize<SessionReceipt>(JsonSerializer.Serialize(r, ReceiptJson.Options), ReceiptJson.Options)!;
        var savedSeal = JsonSerializer.Deserialize<IntegritySeal>(JsonSerializer.Serialize(seal, ReceiptJson.Options), ReceiptJson.Options)!;
        Assert.True(ReceiptIntegrity.Verify(saved, savedSeal).Valid);
        Assert.Equal(seal.Events[0].Hash, seal.Events[1].PreviousHash);
        foreach (var altered in new[] { r with { Summary = "not recorded" }, r with { Events = [r.Events[1], r.Events[0]] },
                     r with { Events = [r.Events[0]] }, r with { Events = [r.Events[0], r.Events[1] with { ProcessId = 31 }] } })
            Assert.False(ReceiptIntegrity.Verify(altered, seal).Valid);
        Assert.False(ReceiptIntegrity.Verify(r, seal with { Events = [seal.Events[0], seal.Events[1] with { PreviousHash = seal.Head }] }).Valid);
    }

    [Fact]
    public void SignedSealRequiresSeparateTrustedKeyAndCannotBeDowngraded()
    {
        var r = new SessionReceipt();
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using var other = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using var verifier = ECDsa.Create();
        verifier.ImportSubjectPublicKeyInfo(key.ExportSubjectPublicKeyInfo(), out _);
        var signed = ReceiptIntegrity.Seal(r, key);
        Assert.True(ReceiptIntegrity.Verify(r, signed, verifier).SignatureVerified);
        Assert.False(ReceiptIntegrity.Verify(r, signed, other).Valid);
        Assert.False(ReceiptIntegrity.Verify(r, signed).Valid);
        Assert.False(ReceiptIntegrity.Verify(r, signed with { Signature = null }, verifier).Valid);
        Assert.False(ReceiptIntegrity.Verify(r, signed with { Signature = "?" }, verifier).Valid);
        var altered = r with { Findings = [new("forged", "value", [])] };
        var forged = ReceiptIntegrity.Seal(altered) with { Signature = signed.Signature };
        Assert.False(ReceiptIntegrity.Verify(altered, forged, verifier).Valid);
    }
}

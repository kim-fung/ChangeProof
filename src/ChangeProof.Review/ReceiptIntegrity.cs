using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using ChangeProof.Core;

namespace ChangeProof.Review;

public sealed record ChainedEvent(int Index, string EventId, string PreviousHash, string Hash);
public sealed record IntegritySeal(string Format, string ReceiptId, string ReceiptHash, string Head,
    IReadOnlyList<ChainedEvent> Events, string? Signature);
public sealed record IntegrityResult(bool Valid, bool SignatureVerified, string Detail);

public static class ReceiptIntegrity
{
    public const string Format = "changeproof-integrity-v1";
    public static string Genesis { get; } = new('0', 64);
    private static readonly JsonSerializerOptions Options = new(ReceiptJson.Options);
    private static readonly JsonSerializerOptions StrictOptions = new(Options) { UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow };

    public static SessionReceipt ReadReceipt(Stream json) => ReadExact<SessionReceipt>(json);
    public static IntegritySeal ReadSeal(Stream json) => ReadExact<IntegritySeal>(json);

    public static IntegrityResult Verify(Stream receiptJson, Stream sealJson, ECDsa? trustedKey = null)
    {
        try { return Verify(ReadReceipt(receiptJson), ReadSeal(sealJson), trustedKey); }
        catch (JsonException) { return new(false, false, "The JSON is not an exact, unambiguous ChangeProof receipt/seal document."); }
    }

    private static T ReadExact<T>(Stream json) where T : class
    {
        using var doc = JsonDocument.Parse(json);
        var value = doc.RootElement.Deserialize<T>(StrictOptions) ?? throw new JsonException("Missing document.");
        var roundTrip = JsonSerializer.SerializeToElement(value, Options);
        // Deserialization can silently drop duplicate fields, fill omitted fields, or normalize an enum.
        if (!CanonicalHash(doc.RootElement).AsSpan().SequenceEqual(CanonicalHash(roundTrip)))
            throw new JsonException("Input contains duplicate, omitted, or non-round-tripping properties.");
        return value;
    }

    public static ChainedEvent ChainEvent(string receiptId, int index, string previousHash, EvidenceEvent entry)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(receiptId);
        ArgumentException.ThrowIfNullOrWhiteSpace(entry.Id);
        if (index < 0 || !IsDigest(previousHash) || (index == 0 && previousHash != Genesis))
            throw new ArgumentException("Invalid event index or predecessor hash.");
        var hash = Digest("event", receiptId, index, previousHash, entry);
        return new(index, entry.Id, previousHash, Hex(hash));
    }

    public static IntegritySeal Seal(SessionReceipt receipt, ECDsa? signingKey = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(receipt.Id);
        var chain = new List<ChainedEvent>();
        var ids = new HashSet<string>(StringComparer.Ordinal);
        var head = Genesis;
        foreach (var e in receipt.Events)
        {
            if (e is null || !ids.Add(e.Id))
                throw new ArgumentException("The receipt has a missing event or duplicate event ID.");
            var link = ChainEvent(receipt.Id, chain.Count, head, e);
            chain.Add(link);
            head = link.Hash;
        }
        var seal = new IntegritySeal(Format, receipt.Id, Hex(Digest("receipt", receipt)), head,
            chain.AsReadOnly(), null);
        if (signingKey is null) return seal;
        RequireP256(signingKey);
        return seal with { Signature = Convert.ToBase64String(signingKey.SignHash(Anchor(seal),
            DSASignatureFormat.IeeeP1363FixedFieldConcatenation)) };
    }

    public static IntegrityResult Verify(SessionReceipt receipt, IntegritySeal seal, ECDsa? trustedKey = null)
    {
        static IntegrityResult Reject(string reason) => new(false, false, reason);
        if (seal is null || receipt is null || seal.Format != Format || receipt.Id != seal.ReceiptId ||
            string.IsNullOrWhiteSpace(receipt.Id) || seal.Events is null || receipt.Events is null ||
            seal.Events.Count != receipt.Events.Count)
            return Reject("Receipt identity, format, or recorded event count does not match.");
        var ids = new HashSet<string>(StringComparer.Ordinal);
        var head = Genesis;
        for (var i = 0; i < receipt.Events.Count; i++)
        {
            var e = receipt.Events[i];
            if (e is null || string.IsNullOrWhiteSpace(e.Id) || !ids.Add(e.Id))
                return Reject($"Missing or duplicate event identity at index {i}.");
            var expected = ChainEvent(receipt.Id, i, head, e);
            if (seal.Events[i] != expected) return Reject($"Event chain mismatch at index {i}.");
            head = expected.Hash;
        }
        if (head != seal.Head || Hex(Digest("receipt", receipt)) != seal.ReceiptHash)
            return Reject("The chain head or full receipt digest does not match the seal.");
        if (seal.Signature is null)
            return trustedKey is null
                ? new(true, false, "The typed receipt matches the unsigned seal as of seal creation, not capture. Origin and completeness are not authenticated.")
                : Reject("A trusted key was supplied but the seal has no signature.");
        if (trustedKey is null)
            return Reject("The seal is signed; verification requires a separately trusted P-256 public key.");
        Span<byte> signature = stackalloc byte[64];
        if (seal.Signature.Length != 88 ||
            !Convert.TryFromBase64String(seal.Signature, signature, out var written) || written != signature.Length ||
            Convert.ToBase64String(signature) != seal.Signature)
            return Reject("Malformed signature.");
        try
        {
            RequireP256(trustedKey);
            return trustedKey.VerifyHash(Anchor(seal), signature, DSASignatureFormat.IeeeP1363FixedFieldConcatenation)
                ? new(true, true, "The typed receipt and events match the trusted signature as of seal creation, not capture. This does not prove complete observation.")
                : Reject("Signature does not match the supplied trusted key.");
        }
        catch (CryptographicException ex) { return Reject(ex.Message); }
    }

    private static void RequireP256(ECDsa key)
    {
        if (key.ExportParameters(false).Curve.Oid.Value != "1.2.840.10045.3.1.7")
            throw new CryptographicException("Only a named ECDSA P-256 key is supported.");
    }

    private static byte[] Anchor(IntegritySeal seal) =>
        Digest("signature", seal.ReceiptId, seal.ReceiptHash, seal.Events.Count, seal.Head);

    private static string Hex(byte[] value) => Convert.ToHexString(value).ToLowerInvariant();
    private static bool IsDigest(string? hash) => hash is { Length: 64 } &&
        hash.All(c => c is >= 'a' and <= 'f' or >= '0' and <= '9');

    private static byte[] Digest(string domain, params object?[] fields)
    {
        return CanonicalHash(JsonSerializer.SerializeToElement(new object[] { Format, domain, fields }, Options));
    }

    private static byte[] CanonicalHash(JsonElement element)
    {
        using var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer)) Canonicalize(writer, element);
        return SHA256.HashData(buffer.GetBuffer().AsSpan(0, checked((int)buffer.Length)));
    }

    private static void Canonicalize(Utf8JsonWriter writer, JsonElement value)
    {
        switch (value.ValueKind)
        {
            case JsonValueKind.Object:
                writer.WriteStartObject();
                foreach (var p in value.EnumerateObject().OrderBy(p => p.Name, StringComparer.Ordinal))
                {
                    writer.WritePropertyName(p.Name);
                    Canonicalize(writer, p.Value);
                }
                writer.WriteEndObject();
                break;
            case JsonValueKind.Array:
                writer.WriteStartArray();
                foreach (var item in value.EnumerateArray()) Canonicalize(writer, item);
                writer.WriteEndArray();
                break;
            default:
                value.WriteTo(writer);
                break;
        }
    }
}

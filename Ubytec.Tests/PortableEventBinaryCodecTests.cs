using System.Security.Cryptography;
using System.Text.Json;
using Ubytec.Language.Portable;
using Xunit;
using static Ubytec.Language.Syntax.TypeSystem.Types;

namespace Ubytec.Tests;

public sealed class PortableEventBinaryCodecTests
{
    [Fact]
    public void FullEffectRoundTripsAndAuthenticatesEveryOrderCoordinate()
    {
        var context = new PortableRuntimeContextId(Guid.NewGuid(), 2);
        var id = new PortableRuntimeEventId(context, 3);
        var parent = new PortableRuntimeEventId(context, 2);
        var site = new PortableTypedActivationSite(1, 2, 3, "artifact");
        var effect = new PortableTemporalEffect(id, PortableTemporalEffectKind.AggregateWrite, 4, 5,
            [parent, parent], 6, new(1, 2, 3, 4, 5, 6, 7, true, PrimitiveType.UInt64),
            new(1, 2, 3, PrimitiveType.UInt64), new(site, new(site, 7, "0A"), site),
            new(1, 2, Guid.NewGuid(), Guid.NewGuid(), 3), PrimitiveType.UInt64,
            new(1, "contract", 2, PrimitiveType.UInt64, 3, 4, 5, 6, "content", "digest"),
            new(1, 2, Guid.NewGuid(), Guid.NewGuid(), "contract", 3, 4),
            new(1, 2, "contract", "digest"));
        var value = new PortablePublishedEvent(3, 4, id, null, null, null, parent, effect,
            PortableEventDomain.Semantic) { Visibility = PortableEventVisibility.Secret };
        byte[] encoded = PortableEventBinaryCodec.Encode(value);
        try
        {
            var decoded = PortableEventBinaryCodec.Decode(encoded);
            Assert.Equal(JsonSerializer.Serialize(value), JsonSerializer.Serialize(decoded));
            Assert.Equal(encoded, PortableEventBinaryCodec.Encode(decoded));
            Assert.Throws<InvalidDataException>(() => PortableEventBinaryCodec.Decode(encoded[..^1]));
            Assert.Throws<InvalidDataException>(() => PortableEventBinaryCodec.Decode([.. encoded, 0]));
        }
        finally { CryptographicOperations.ZeroMemory(encoded); }
        using var cipher = new AesGcm(RandomNumberGenerator.GetBytes(32), 16);
        var order = value.ProjectPublic();
        var sealedValue = PortableEncryptedEventPayload.Seal(cipher, value, order, 1);
        Assert.Equal(JsonSerializer.Serialize(value), JsonSerializer.Serialize(sealedValue.Open(cipher, order)));
        Assert.ThrowsAny<CryptographicException>(() => sealedValue.Open(cipher, order with { LogicalTime = 99 }));
        Assert.ThrowsAny<CryptographicException>(() => sealedValue.Open(cipher, order with { Dependencies = [] }));
        sealedValue.Ciphertext[0] ^= 1;
        Assert.ThrowsAny<CryptographicException>(() => sealedValue.Open(cipher, order));
    }

    [Fact]
    public void ScalarLifecycleAndDiagnosticFieldsRoundTrip()
    {
        var ctx = new PortableRuntimeContextId(Guid.NewGuid(), 1);
        var id = new PortableRuntimeEventId(ctx, 1);
        var activation = new PortableActivationId(ctx, 2);
        var instance = new PortableLoadedInstanceId(ctx.Session, 3);
        var occurrence = new PortableInstructionOccurrence("digest", 4, 5);
        var value = new PortablePublishedEvent(1, 1, id,
            new(id, activation, instance, 4, PortableLifecycleKind.Abort),
            new(id, activation, instance, occurrence),
            new(id, activation, instance, "artifact", 12, 4, new(occurrence, true), 2),
            null, Scalar: new(1, PortableScalarBoundaryKind.Trap, 3, occurrence, 99, 4, "reason ñ"),
            Scope: new(id, new(activation, 6), instance, 7, true)) { Visibility = PortableEventVisibility.Secret };
        byte[] bytes = PortableEventBinaryCodec.Encode(value);
        try { Assert.Equal(JsonSerializer.Serialize(value), JsonSerializer.Serialize(PortableEventBinaryCodec.Decode(bytes))); }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }
}

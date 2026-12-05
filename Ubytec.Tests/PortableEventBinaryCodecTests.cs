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

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void OptionalPredecessorPreservesRecordContractAndPublicProjection(bool secret)
    {
        var ctx = new PortableRuntimeContextId(Guid.NewGuid(), 1);
        var id = new PortableRuntimeEventId(ctx, 3);
        var parent = new PortableRuntimeEventId(ctx, 2);
        var other = new PortableRuntimeEventId(new(Guid.NewGuid(), 1), 2);
        var visibility = secret ? PortableEventVisibility.Secret : PortableEventVisibility.Public;
        PortablePublishedEvent Make(PortableRuntimeEventId? dependency) =>
            new PortablePublishedEvent(3, 5, id, null, null, null, dependency)
            { Visibility = visibility };

        var value = Make(parent);
        var equivalent = Make(parent);
        Assert.Equal(value, equivalent);
        Assert.Equal(value.GetHashCode(), equivalent.GetHashCode());
        Assert.NotEqual(value, Make(null));
        Assert.NotEqual(value, Make(other));
        Assert.Equal(value, value with { Dependency = parent });
        Assert.Equal(Make(null), value with { Dependency = null });
        Assert.Equal(Make(other), value with { Dependency = other });
        Assert.Equal(parent, value.Dependency);
        var (_, _, _, _, _, _, dependency, _, _, _, _) = value;
        Assert.Equal(parent, dependency);

        // A public record can be copied with a different identity without
        // rebasing its explicitly supplied predecessor.
        var copied = value with { Id = other };
        Assert.Equal(parent, copied.Dependency);
        var order = copied.ProjectPublic();
        Assert.Equal(parent, Assert.Single(order.Dependencies));
        Assert.Equal(other, order.Id);
        if (secret) Assert.Null(order.PublicEvent);
        else Assert.Same(copied, order.PublicEvent);

        byte[] bytes = PortableEventBinaryCodec.Encode(value);
        try
        {
            var decoded = PortableEventBinaryCodec.Decode(bytes);
            Assert.Equal(value, decoded);
            Assert.Equal(bytes, PortableEventBinaryCodec.Encode(decoded));
            Assert.Equal(value, JsonSerializer.Deserialize<PortablePublishedEvent>(JsonSerializer.Serialize(value)));
        }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }

    [Fact]
    public void CompactResourceFieldsPreserveIndependentRecordValuesAndClearToCanonicalEmpty()
    {
        var id = new PortableRuntimeEventId(new(Guid.NewGuid(), 1), 2);
        var plain = new PortableTemporalEffect(id, PortableTemporalEffectKind.Yield, 1, 0,
            Array.Empty<PortableRuntimeEventId>());
        var shared = new PortableSharedEffectData(1, 2, 3, 4, 5, 6, 7, true, PrimitiveType.UInt64);
        var message = new PortableMessageEffectData(1, 2, 3, PrimitiveType.UInt64);
        var combined = plain with { Shared = shared, Message = message, ReferentType = PrimitiveType.UInt64 };
        var equivalent = new PortableTemporalEffect(id, PortableTemporalEffectKind.Yield, 1, 0,
            plain.Dependencies, Shared: shared, Message: message, ReferentType: PrimitiveType.UInt64);
        Assert.Equal(equivalent, combined);
        Assert.Equal(equivalent.GetHashCode(), combined.GetHashCode());
        Assert.NotEqual(plain, combined);
        Assert.Equal(shared, combined.Shared);
        Assert.Equal(message, combined.Message);
        Assert.Null(plain.Shared);
        Assert.Null(plain.Message);
        Assert.Equal(plain, combined with { Message = null, Shared = null, ReferentType = null });
        Assert.Equal(plain.GetHashCode(), (combined with { Shared = null, ReferentType = null, Message = null }).GetHashCode());
        var changed = combined with { Message = null };
        Assert.Equal(shared, changed.Shared);
        Assert.Null(changed.Message);
        Assert.Equal(message, combined.Message);
        Assert.Equal(JsonSerializer.Serialize(combined),
            JsonSerializer.Serialize(JsonSerializer.Deserialize<PortableTemporalEffect>(JsonSerializer.Serialize(combined))));
    }

    [Fact]
    public void CompactObservationsPreserveIndependentFieldsAndCanonicalEquality()
    {
        var ctx = new PortableRuntimeContextId(Guid.NewGuid(), 1);
        var id = new PortableRuntimeEventId(ctx, 2);
        var predecessor = new PortableRuntimeEventId(ctx, 1);
        var activation = new PortableActivationId(ctx, 2);
        var instance = new PortableLoadedInstanceId(ctx.Session, 3);
        var lifecycle = new PortableLifecycleEvent(id, activation, instance, 4, PortableLifecycleKind.Abort);
        var occurrence = new PortableInstructionOccurrence("digest", 4, 5);
        var instruction = new PortableRuntimeEvent(id, activation, instance, occurrence);
        var plain = new PortablePublishedEvent(2, 2, id, null, null, null, null);
        var single = plain with { Dependency = predecessor };
        var multiple = single with { Lifecycle = lifecycle, Instruction = instruction };
        var direct = new PortablePublishedEvent(2, 2, id, lifecycle, instruction, null, predecessor);
        Assert.Equal(direct, multiple);
        Assert.Equal(direct.GetHashCode(), multiple.GetHashCode());
        Assert.Equal(single, multiple with { Instruction = null, Lifecycle = null });
        Assert.Equal(plain, multiple with { Lifecycle = null, Dependency = null, Instruction = null });
        Assert.Equal(lifecycle, multiple.Lifecycle);
        Assert.Equal(instruction, multiple.Instruction);
        Assert.Equal(predecessor, multiple.Dependency);
        Assert.Null(single.Lifecycle);
        Assert.Null(plain.Dependency);
        var copied = multiple with { Id = new(ctx, 3) };
        Assert.Equal(predecessor, copied.Dependency);
        Assert.Equal(lifecycle, copied.Lifecycle);
        Assert.Equal(instruction, copied.Instruction);
        Assert.Equal(direct, JsonSerializer.Deserialize<PortablePublishedEvent>(JsonSerializer.Serialize(multiple)));
    }

    [Fact]
    public void SharedEffectIdentityPreservesIndependentPublicRecordFields()
    {
        var ctx = new PortableRuntimeContextId(Guid.NewGuid(), 1);
        var id = new PortableRuntimeEventId(ctx, 2);
        var other = new PortableRuntimeEventId(ctx, 3);
        var effect = new PortableTemporalEffect(id, PortableTemporalEffectKind.Yield, 1, 0,
            Array.Empty<PortableRuntimeEventId>());
        var otherEffect = effect with { Id = other };
        var plain = new PortablePublishedEvent(2, 2, id, null, null, null, null);
        var common = plain with { Effect = effect };
        var direct = new PortablePublishedEvent(2, 2, id, null, null, null, null, effect);
        Assert.Equal(common, direct);
        Assert.Equal(common.GetHashCode(), direct.GetHashCode());
        Assert.Same(effect, common.Effect);
        Assert.Equal(id, common.Id);
        var mismatch = common with { Id = other };
        Assert.Equal(other, mismatch.Id);
        Assert.Same(effect, mismatch.Effect);
        Assert.Equal(new PortablePublishedEvent(2, 2, other, null, null, null, null, effect), mismatch);
        Assert.Equal(common, mismatch with { Id = id });
        Assert.Equal(plain, common with { Effect = null });
        var rebased = common with { Effect = otherEffect, Id = other };
        Assert.Equal(rebased, common with { Id = other, Effect = otherEffect });
        Assert.Equal(other, rebased.Id);
        Assert.Same(otherEffect, rebased.Effect);
        Assert.Equal(id, (common with { Effect = otherEffect }).Id);
        Assert.Equal(id, common.ProjectPublic().Id);
        Assert.Equal(other, mismatch.ProjectPublic().Id);
        var secret = common with { Visibility = PortableEventVisibility.Secret };
        Assert.Null(secret.ProjectPublic().PublicEvent);
        Assert.Equal(id, secret.ProjectPublic().Id);
        string json = JsonSerializer.Serialize(mismatch);
        Assert.Equal(json, JsonSerializer.Serialize(JsonSerializer.Deserialize<PortablePublishedEvent>(json)));
        byte[] bytes = PortableEventBinaryCodec.Encode(common);
        try { Assert.Equal(JsonSerializer.Serialize(common),
            JsonSerializer.Serialize(PortableEventBinaryCodec.Decode(bytes))); }
        finally { CryptographicOperations.ZeroMemory(bytes); }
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

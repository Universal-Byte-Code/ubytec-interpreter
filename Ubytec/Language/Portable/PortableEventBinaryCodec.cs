using System.Buffers.Binary;
using System.Security.Cryptography;
using static Ubytec.Language.Syntax.TypeSystem.Types;

namespace Ubytec.Language.Portable;

/// <summary>Version-local binary event codec for encrypted in-process history.
/// Explicit fields, little-endian fixed integers, length-delimited UTF-16 code
/// units (no replacement of malformed surrogate pairs), presence bits and
/// ordered dependency lists. Not the persistent UBC journal format.
/// The first pass counts; the second writes into a single exact-sized buffer.
/// No discarded plaintext buffers are produced during growth.</summary>
internal static class PortableEventBinaryCodec
{
    private const uint Version = 1;

    internal sealed class Writer(byte[]? buffer, IncrementalHash? hash = null)
    {
        internal int Position { get; private set; }

        internal void Flush()
        {
            if (hash is null) throw new InvalidOperationException("Not a streaming writer.");
            var written = buffer!.AsSpan(0, Position);
            try { hash.AppendData(written); }
            finally { CryptographicOperations.ZeroMemory(written); Position = 0; }
        }

        private Span<byte> Take(int count)
        {
            if (hash is not null && count > buffer!.Length - Position)
                Flush();
            int start = Position;
            Position = checked(Position + count);
            return buffer is null ? Span<byte>.Empty : buffer.AsSpan(start, count);
        }
        internal void U64(ulong value) { var s = Take(8); if (!s.IsEmpty) BinaryPrimitives.WriteUInt64LittleEndian(s, value); }
        internal void U32(uint value) { var s = Take(4); if (!s.IsEmpty) BinaryPrimitives.WriteUInt32LittleEndian(s, value); }
        internal void I32(int value) => U32(unchecked((uint)value));
        internal void Bool(bool value) { var s = Take(1); if (!s.IsEmpty) s[0] = value ? (byte)1 : (byte)0; }
        internal void Guid(Guid value) { var s = Take(16); if (!s.IsEmpty && !value.TryWriteBytes(s)) throw new InvalidDataException("GUID extent."); }
        internal void Bytes(ReadOnlySpan<byte> value)
        {
            I32(value.Length);
            if (hash is not null)
            {
                while (!value.IsEmpty)
                {
                    int count = Math.Min(value.Length, buffer!.Length);
                    value[..count].CopyTo(Take(count));
                    value = value[count..];
                }
                return;
            }
            var destination = Take(value.Length);
            if (buffer is not null) value.CopyTo(destination);
        }
        internal void String(string? value)
        {
            if (value is null) { I32(-1); return; }
            I32(value.Length);
            if (hash is not null)
            {
                for (int offset = 0; offset < value.Length;)
                {
                    int count = Math.Min(value.Length - offset, buffer!.Length / 2);
                    var chunk = Take(count * 2);
                    for (int i = 0; i < count; ++i)
                        BinaryPrimitives.WriteUInt16LittleEndian(chunk[(i * 2)..], value[offset + i]);
                    offset += count;
                }
                return;
            }
            var s = Take(checked(value.Length * 2));
            if (buffer is not null)
                for (int i = 0; i < value.Length; ++i)
                    BinaryPrimitives.WriteUInt16LittleEndian(s[(i * 2)..], value[i]);
        }
    }

    internal sealed class Reader(byte[] buffer)
    {
        internal int Position { get; private set; }
        internal int Remaining => buffer.Length - Position;
        private ReadOnlySpan<byte> Take(int count)
        {
            if (count < 0 || count > Remaining) throw new InvalidDataException("Truncated event record.");
            int start = Position;
            Position += count;
            return buffer.AsSpan(start, count);
        }
        internal ulong U64() => BinaryPrimitives.ReadUInt64LittleEndian(Take(8));
        internal uint U32() => BinaryPrimitives.ReadUInt32LittleEndian(Take(4));
        internal int I32() => unchecked((int)U32());
        internal bool Bool() => Take(1)[0] switch
        { 0 => false, 1 => true, _ => throw new InvalidDataException("Invalid presence flag.") };
        internal Guid Guid() => new(Take(16));
        internal ReadOnlySpan<byte> Bytes() => Take(I32());
        internal string? String()
        {
            int count = I32();
            if (count == -1) return null;
            if (count < 0 || count > Remaining / 2) throw new InvalidDataException("Invalid event string extent.");
            int offset = Position;
            Take(count * 2);
            return string.Create(count, (buffer, offset), static (chars, state) =>
            {
                for (int i = 0; i < chars.Length; ++i)
                    chars[i] = (char)BinaryPrimitives.ReadUInt16LittleEndian(state.buffer.AsSpan(state.offset + i * 2, 2));
            });
        }
    }

    private static void WriteEdges(Writer w, IReadOnlyList<PortableRuntimeEventId> values)
    {
        w.I32(values.Count);
        foreach (var value in values) WritePortableRuntimeEventId(w, value);
    }

    private static IReadOnlyList<PortableRuntimeEventId> ReadEdges(Reader r)
    {
        int count = r.I32();
        if (count < 0 || count > r.Remaining / 32) throw new InvalidDataException("Invalid event dependency extent.");
        if (count == 0) return Array.Empty<PortableRuntimeEventId>();
        var values = new PortableRuntimeEventId[count];
        for (int i = 0; i < values.Length; ++i) values[i] = ReadPortableRuntimeEventId(r);
        return Array.AsReadOnly(values);
    }

    internal static byte[] Encode(PortablePublishedEvent value)
    {
        var counter = new Writer(null);
        counter.U32(Version);
        WritePortablePublishedEvent(counter, value);
        byte[] buffer = new byte[counter.Position];
        try
        {
            var writer = new Writer(buffer);
            writer.U32(Version);
            WritePortablePublishedEvent(writer, value);
            if (writer.Position != buffer.Length) throw new InvalidDataException("Event extent changed.");
            return buffer;
        }
        catch { CryptographicOperations.ZeroMemory(buffer); throw; }
    }

    internal static PortablePublishedEvent Decode(byte[] buffer)
    {
        var reader = new Reader(buffer);
        if (reader.U32() != Version) throw new InvalidDataException("Unsupported event codec.");
        var value = ReadPortablePublishedEvent(reader);
        if (reader.Remaining != 0) throw new InvalidDataException("Trailing event bytes.");
        return value;
    }

    internal static byte[] Associated(PortableOrderedEvent order)
    {
        if (order.Visibility != PortableEventVisibility.Secret || order.PublicEvent is not null)
            throw new CryptographicException("Expected secret event order.");
        // The associated data is public, but must be exact and domain-bound.
        // Build through the same typed field encoding as the payload.
        return AssociatedCore(order);
    }

    private static byte[] AssociatedCore(PortableOrderedEvent order)
    {
        byte[] bytes = new byte[checked(4 + 8 + 8 + 32 + 8 + 4 + order.Dependencies.Count * 32)];
        var w = new Writer(bytes);
        w.U32(0x31444145); // EAD1
        w.U64(order.CommitSequence);
        w.U64(order.LogicalTime);
        WritePortableRuntimeEventId(w, order.Id);
        w.U64((ulong)order.Visibility);
        WriteEdges(w, order.Dependencies);
        if (w.Position != bytes.Length) throw new InvalidDataException("Event order extent changed.");
        return bytes;
    }

    // Exact replay projection, not the encrypted full event envelope.
    // Normalize only the identity coordinates omitted by historical replay.
    // No session GUIDs, diagnostic-only fault/scope fields or redundant IDs.
    internal static void WriteReplayEvent(Writer w, PortablePublishedEvent e)
    {
        w.U64(e.CommitSequence);
        w.U64(e.LogicalTime);
        WriteReplayId(w, e.Id);
        w.U64((ulong)e.Visibility);
        w.Bool(e.Lifecycle is not null);
        if (e.Lifecycle is { } lifecycle) w.U64((ulong)lifecycle.Kind);
        WriteOptionalU64(w, e.Lifecycle?.Activation.Ordinal ?? e.Instruction?.Activation.Ordinal);
        WriteOptionalU64(w, e.Lifecycle?.Instance.Ordinal ?? e.Instruction?.Instance.Ordinal);
        uint? function = e.Lifecycle?.FunctionIndex ?? e.Instruction?.Occurrence.FunctionIndex;
        w.Bool(function.HasValue);
        if (function.HasValue) w.U32(function.Value);
        w.Bool(e.Instruction is not null);
        if (e.Instruction is { } instruction) WritePortableInstructionOccurrence(w, instruction.Occurrence);
        w.Bool(e.Scalar is not null);
        if (e.Scalar is { } scalar) WritePortableScalarEventData(w, scalar);
        w.Bool(e.Dependency.HasValue);
        if (e.Dependency is { } dependency) WriteReplayId(w, dependency);
        w.Bool(e.Effect is not null);
        if (e.Effect is not { } effect) return;
        w.U64((ulong)effect.Kind);
        w.U64(effect.Round);
        w.U64(effect.Value);
        w.U64(effect.Auxiliary);
        w.Bool(effect.Shared is not null);
        if (effect.Shared is { } shared) WritePortableSharedEffectData(w, shared);
        w.Bool(effect.Message is not null);
        if (effect.Message is { } message) WritePortableMessageEffectData(w, message);
        w.Bool(effect.Typed is not null);
        if (effect.Typed is { } typed) WritePortableTypedEventData(w, typed);
        w.Bool(effect.DesignationMessage is not null);
        if (effect.DesignationMessage is { } designation) WritePortableDesignationMessageEffectData(w, designation);
        w.Bool(effect.ReferentType.HasValue);
        if (effect.ReferentType is { } referent) w.U64((ulong)referent);
        w.Bool(effect.Aggregate is not null);
        if (effect.Aggregate is { } aggregate) WritePortableAggregateEffectData(w, aggregate);
        w.Bool(effect.AggregateMessage is not null);
        if (effect.AggregateMessage is { } aggregateMessage) WritePortableAggregateMessageEffectData(w, aggregateMessage);
        w.Bool(effect.AggregateValueMessage is not null);
        if (effect.AggregateValueMessage is { } aggregateValue) WritePortableAggregateValueMessageEffectData(w, aggregateValue);
        w.I32(effect.Dependencies.Count);
        foreach (var edge in effect.Dependencies) WriteReplayId(w, edge);
    }

    private static void WriteOptionalU64(Writer w, ulong? value)
    {
        w.Bool(value.HasValue);
        if (value.HasValue) w.U64(value.Value);
    }

    private static void WriteReplayId(Writer w, PortableRuntimeEventId value)
    {
        w.U64(value.Context.Ordinal);
        w.U64(value.Sequence);
    }

    // Protected sequences are closed over explicit runtime schemas.
    // Unknown secret types fail closed rather than invoking a serializer.
    internal static byte[] EncodeProtected<T>(T value)
    {
        if (value is byte[] row) return row.ToArray();
        var counter = new Writer(null);
        WriteProtected(counter, value);
        byte[] bytes = new byte[counter.Position];
        try
        {
            var writer = new Writer(bytes);
            WriteProtected(writer, value);
            if (writer.Position != bytes.Length) throw new InvalidDataException("Protected row extent changed.");
            return bytes;
        }
        catch { CryptographicOperations.ZeroMemory(bytes); throw; }
    }

    private static void WriteProtected<T>(Writer w, T value)
    {
        switch (value)
        {
            case string text:
                w.String(text);
                break;
            case PortableJournalEntry row:
                w.U64(row.Ordinal);
                w.U64(row.Round);
                w.U64((ulong)row.Kind);
                w.U64(row.Value);
                break;
            case PortableScalarBoundary row:
                w.U64(row.Round);
                w.U64((ulong)row.Kind);
                WritePortablePublishedEvent(w, row.Event);
                w.U64(row.Fuel);
                w.Bool(row.Occurrence.HasValue);
                if (row.Occurrence is { } occurrence) WritePortableInstructionOccurrence(w, occurrence);
                WriteOptionalU64(w, row.Result);
                break;
            case PortableScalarResultStorage.Cell row:
                // Fixed extent: secret null and value results have identical ciphertext lengths.
                w.Bool(row.Value.HasValue);
                w.U64(row.Value.GetValueOrDefault());
                break;
            case PortableSnapshotContext row:
                WriteSnapshotContext(w, row);
                break;
            default:
                throw new NotSupportedException("No binary codec for protected history type.");
        }
    }

    internal static T DecodeProtected<T>(byte[] bytes)
    {
        if (typeof(T) == typeof(byte[])) return (T)(object)bytes.ToArray();
        var r = new Reader(bytes);
        object value;
        if (typeof(T) == typeof(string))
            value = r.String() ?? throw new InvalidDataException("Null protected string.");
        else if (typeof(T) == typeof(PortableJournalEntry))
            value = new PortableJournalEntry(r.U64(), r.U64(), (PortableAdmissionKind)r.U64(), r.U64());
        else if (typeof(T) == typeof(PortableScalarBoundary))
            value = new PortableScalarBoundary(r.U64(), (PortableScalarBoundaryKind)r.U64(),
                ReadPortablePublishedEvent(r), r.U64(),
                r.Bool() ? ReadPortableInstructionOccurrence(r) : (PortableInstructionOccurrence?)null,
                r.Bool() ? r.U64() : (ulong?)null);
        else if (typeof(T) == typeof(PortableScalarResultStorage.Cell))
        {
            bool present = r.Bool();
            ulong bits = r.U64();
            if (!present && bits != 0) throw new InvalidDataException("Noncanonical absent scalar result.");
            value = new PortableScalarResultStorage.Cell(present ? bits : (ulong?)null);
        }
        else if (typeof(T) == typeof(PortableSnapshotContext))
            value = new PortableSnapshotContext(r.U64(),
                r.String() ?? throw new InvalidDataException("Null context status."), r.Bool(), r.Bool(),
                r.Bool() ? r.U64() : (ulong?)null, (PortableEventVisibility)r.U64());
        else throw new NotSupportedException("No binary codec for protected history type.");
        if (r.Remaining != 0) throw new InvalidDataException("Trailing protected row bytes.");
        return (T)value;
    }

    internal static void WriteSnapshotContext(Writer w, PortableSnapshotContext row)
    {
        w.U64(row.Ordinal);
        w.String(row.Status);
        w.Bool(row.Clock);
        w.Bool(row.Timer);
        WriteOptionalU64(w, row.Deadline);
        w.U64((ulong)row.Visibility);
    }

    private static void WritePortableRuntimeContextId(Writer w, PortableRuntimeContextId v)
    {
        w.Guid(v.Session);
        w.U64(v.Ordinal);
    }

    private static PortableRuntimeContextId ReadPortableRuntimeContextId(Reader r) => new(
        r.Guid(),
        r.U64());

    private static void WritePortableRuntimeEventId(Writer w, PortableRuntimeEventId v)
    {
        WritePortableRuntimeContextId(w, v.Context);
        w.U64(v.Sequence);
    }

    private static PortableRuntimeEventId ReadPortableRuntimeEventId(Reader r) => new(
        ReadPortableRuntimeContextId(r),
        r.U64());

    private static void WritePortableActivationId(Writer w, PortableActivationId v)
    {
        WritePortableRuntimeContextId(w, v.Context);
        w.U64(v.Ordinal);
    }

    private static PortableActivationId ReadPortableActivationId(Reader r) => new(
        ReadPortableRuntimeContextId(r),
        r.U64());

    private static void WritePortableLoadedInstanceId(Writer w, PortableLoadedInstanceId v)
    {
        w.Guid(v.Session);
        w.U64(v.Ordinal);
    }

    private static PortableLoadedInstanceId ReadPortableLoadedInstanceId(Reader r) => new(
        r.Guid(),
        r.U64());

    private static void WritePortableScopeInstanceId(Writer w, PortableScopeInstanceId v)
    {
        WritePortableActivationId(w, v.Activation);
        w.U64(v.Ordinal);
    }

    private static PortableScopeInstanceId ReadPortableScopeInstanceId(Reader r) => new(
        ReadPortableActivationId(r),
        r.U64());

    private static void WritePortableInstructionOccurrence(Writer w, PortableInstructionOccurrence v)
    {
        w.String(v.ExecutableDigest);
        w.U32(v.FunctionIndex);
        w.U32(v.InstructionOffset);
    }

    private static PortableInstructionOccurrence ReadPortableInstructionOccurrence(Reader r) => new(
        r.String()!,
        r.U32(),
        r.U32());

    private static void WritePortableLifecycleEvent(Writer w, PortableLifecycleEvent v)
    {
        WritePortableRuntimeEventId(w, v.Id);
        WritePortableActivationId(w, v.Activation);
        WritePortableLoadedInstanceId(w, v.Instance);
        w.U32(v.FunctionIndex);
        w.U64(unchecked((ulong)v.Kind));
    }

    private static PortableLifecycleEvent ReadPortableLifecycleEvent(Reader r) => new(
        ReadPortableRuntimeEventId(r),
        ReadPortableActivationId(r),
        ReadPortableLoadedInstanceId(r),
        r.U32(),
        unchecked((PortableLifecycleKind)r.U64()));

    private static void WritePortableRuntimeEvent(Writer w, PortableRuntimeEvent v)
    {
        WritePortableRuntimeEventId(w, v.Id);
        WritePortableActivationId(w, v.Activation);
        WritePortableLoadedInstanceId(w, v.Instance);
        WritePortableInstructionOccurrence(w, v.Occurrence);
    }

    private static PortableRuntimeEvent ReadPortableRuntimeEvent(Reader r) => new(
        ReadPortableRuntimeEventId(r),
        ReadPortableActivationId(r),
        ReadPortableLoadedInstanceId(r),
        ReadPortableInstructionOccurrence(r));

    private static void WritePortableElfAttribution(Writer w, PortableElfAttribution v)
    {
        WritePortableInstructionOccurrence(w, v.Occurrence);
        w.Bool(v.ExactUd2);
        w.U64(unchecked((ulong)v.TrapKind));
        w.Bool(v.InputIndex is not null); if (v.InputIndex is not null) { w.I32(v.InputIndex.Value); }
    }

    private static PortableElfAttribution ReadPortableElfAttribution(Reader r) => new(
        ReadPortableInstructionOccurrence(r),
        r.Bool(),
        unchecked((PortableTrapKind)r.U64()),
        r.Bool() ? r.I32() : (int?)null);

    private static void WritePortableRuntimeFault(Writer w, PortableRuntimeFault v)
    {
        WritePortableRuntimeEventId(w, v.Id);
        WritePortableActivationId(w, v.Activation);
        WritePortableLoadedInstanceId(w, v.Instance);
        w.String(v.ArtifactDigest);
        w.Bool(v.ImageOffset is not null); if (v.ImageOffset is not null) { w.U64(v.ImageOffset.Value); }
        w.I32(v.Signal);
        w.Bool(v.Attribution is not null); if (v.Attribution is not null) { WritePortableElfAttribution(w, v.Attribution.Value); }
        w.Bool(v.SignalCode is not null); if (v.SignalCode is not null) { w.I32(v.SignalCode.Value); }
    }

    private static PortableRuntimeFault ReadPortableRuntimeFault(Reader r) => new(
        ReadPortableRuntimeEventId(r),
        ReadPortableActivationId(r),
        ReadPortableLoadedInstanceId(r),
        r.String()!,
        r.Bool() ? r.U64() : (ulong?)null,
        r.I32(),
        r.Bool() ? ReadPortableElfAttribution(r) : (PortableElfAttribution?)null,
        r.Bool() ? r.I32() : (int?)null);

    private static void WritePortableObservedScopeEvent(Writer w, PortableObservedScopeEvent v)
    {
        WritePortableRuntimeEventId(w, v.Id);
        WritePortableScopeInstanceId(w, v.Scope);
        WritePortableLoadedInstanceId(w, v.Instance);
        w.I32(v.Region);
        w.Bool(v.Enter);
    }

    private static PortableObservedScopeEvent ReadPortableObservedScopeEvent(Reader r) => new(
        ReadPortableRuntimeEventId(r),
        ReadPortableScopeInstanceId(r),
        ReadPortableLoadedInstanceId(r),
        r.I32(),
        r.Bool());

    private static void WritePortableTypedActivationSite(Writer w, PortableTypedActivationSite v)
    {
        w.U64(v.InstanceOrdinal);
        w.U64(v.ActivationOrdinal);
        w.U32(v.FunctionIndex);
        w.String(v.ArtifactDigest);
    }

    private static PortableTypedActivationSite ReadPortableTypedActivationSite(Reader r) => new(
        r.U64(),
        r.U64(),
        r.U32(),
        r.String()!);

    private static void WritePortableTypedInstructionSite(Writer w, PortableTypedInstructionSite v)
    {
        WritePortableTypedActivationSite(w, v.Activation);
        w.I32(v.InstructionOrdinal);
        w.String(v.Opcode);
    }

    private static PortableTypedInstructionSite ReadPortableTypedInstructionSite(Reader r) => new(
        ReadPortableTypedActivationSite(r),
        r.I32(),
        r.String()!);

    private static void WritePortableTypedEventData(Writer w, PortableTypedEventData v)
    {
        WritePortableTypedActivationSite(w, v.Activation);
        w.Bool(v.Instruction is not null); if (v.Instruction is not null) { WritePortableTypedInstructionSite(w, v.Instruction!); }
        w.Bool(v.Callee is not null); if (v.Callee is not null) { WritePortableTypedActivationSite(w, v.Callee!); }
    }

    private static PortableTypedEventData ReadPortableTypedEventData(Reader r) => new(
        ReadPortableTypedActivationSite(r),
        r.Bool() ? ReadPortableTypedInstructionSite(r) : (PortableTypedInstructionSite?)null,
        r.Bool() ? ReadPortableTypedActivationSite(r) : (PortableTypedActivationSite?)null);

    private static void WritePortableScalarEventData(Writer w, PortableScalarEventData v)
    {
        w.U64(v.Round);
        w.U64(unchecked((ulong)v.Kind));
        w.U64(v.Fuel);
        w.Bool(v.Occurrence is not null); if (v.Occurrence is not null) { WritePortableInstructionOccurrence(w, v.Occurrence.Value); }
        w.Bool(v.Result is not null); if (v.Result is not null) { w.U64(v.Result.Value); }
        w.Bool(v.TargetFunction is not null); if (v.TargetFunction is not null) { w.U32(v.TargetFunction.Value); }
        w.String(v.FaultReason);
    }

    private static PortableScalarEventData ReadPortableScalarEventData(Reader r) => new(
        r.U64(),
        unchecked((PortableScalarBoundaryKind)r.U64()),
        r.U64(),
        r.Bool() ? ReadPortableInstructionOccurrence(r) : (PortableInstructionOccurrence?)null,
        r.Bool() ? r.U64() : (ulong?)null,
        r.Bool() ? r.U32() : (uint?)null,
        r.String());

    private static void WritePortableSharedEffectData(Writer w, PortableSharedEffectData v)
    {
        w.U64(v.Location);
        w.U64(v.Before);
        w.U64(v.After);
        w.U64(v.BeforeVersion);
        w.U64(v.AfterVersion);
        w.U64(v.Operand);
        w.U64(v.Expected);
        w.Bool(v.Written);
        w.U64(unchecked((ulong)v.Primitive));
    }

    private static PortableSharedEffectData ReadPortableSharedEffectData(Reader r) => new(
        r.U64(),
        r.U64(),
        r.U64(),
        r.U64(),
        r.U64(),
        r.U64(),
        r.U64(),
        r.Bool(),
        unchecked((PrimitiveType)r.U64()));

    private static void WritePortableMessageEffectData(Writer w, PortableMessageEffectData v)
    {
        w.U64(v.Source);
        w.U64(v.Destination);
        w.U64(v.Payload);
        w.Bool(v.PayloadType is not null); if (v.PayloadType is not null) { w.U64(unchecked((ulong)v.PayloadType.Value)); }
    }

    private static PortableMessageEffectData ReadPortableMessageEffectData(Reader r) => new(
        r.U64(),
        r.U64(),
        r.U64(),
        r.Bool() ? unchecked((PrimitiveType)r.U64()) : (PrimitiveType?)null);

    private static void WritePortableDesignationMessageEffectData(Writer w, PortableDesignationMessageEffectData v)
    {
        w.U64(v.Source);
        w.U64(v.Destination);
        w.Guid(v.SourceBinder);
        w.Guid(v.DestinationBinder);
        w.Bool(v.Location is not null); if (v.Location is not null) { w.U64(v.Location.Value); }
        w.U64(unchecked((ulong)v.Primitive));
    }

    private static PortableDesignationMessageEffectData ReadPortableDesignationMessageEffectData(Reader r) => new(
        r.U64(),
        r.U64(),
        r.Guid(),
        r.Guid(),
        r.Bool() ? r.U64() : (ulong?)null,
        unchecked((PrimitiveType)r.U64()));

    private static void WritePortableAggregateEffectData(Writer w, PortableAggregateEffectData v)
    {
        w.U64(v.Location);
        w.String(v.Contract);
        w.Bool(v.Leaf is not null); if (v.Leaf is not null) { w.I32(v.Leaf.Value); }
        w.Bool(v.Primitive is not null); if (v.Primitive is not null) { w.U64(unchecked((ulong)v.Primitive.Value)); }
        w.U64(v.BeforeVersion);
        w.U64(v.AfterVersion);
        w.Bool(v.Before is not null); if (v.Before is not null) { w.U64(v.Before.Value); }
        w.Bool(v.After is not null); if (v.After is not null) { w.U64(v.After.Value); }
        w.String(v.InitialContent);
        w.String(v.ContentDigest);
    }

    private static PortableAggregateEffectData ReadPortableAggregateEffectData(Reader r) => new(
        r.U64(),
        r.String()!,
        r.Bool() ? r.I32() : (int?)null,
        r.Bool() ? unchecked((PrimitiveType)r.U64()) : (PrimitiveType?)null,
        r.U64(),
        r.U64(),
        r.Bool() ? r.U64() : (ulong?)null,
        r.Bool() ? r.U64() : (ulong?)null,
        r.String(),
        r.String());

    private static void WritePortableAggregateMessageEffectData(Writer w, PortableAggregateMessageEffectData v)
    {
        w.U64(v.Source);
        w.U64(v.Destination);
        w.Guid(v.SourceBinder);
        w.Guid(v.DestinationBinder);
        w.String(v.Contract);
        w.Bool(v.Location is not null); if (v.Location is not null) { w.U64(v.Location.Value); }
        w.Bool(v.Leaf is not null); if (v.Leaf is not null) { w.I32(v.Leaf.Value); }
    }

    private static PortableAggregateMessageEffectData ReadPortableAggregateMessageEffectData(Reader r) => new(
        r.U64(),
        r.U64(),
        r.Guid(),
        r.Guid(),
        r.String()!,
        r.Bool() ? r.U64() : (ulong?)null,
        r.Bool() ? r.I32() : (int?)null);

    private static void WritePortableAggregateValueMessageEffectData(Writer w, PortableAggregateValueMessageEffectData v)
    {
        w.U64(v.Source);
        w.U64(v.Destination);
        w.String(v.Contract);
        w.String(v.ContentDigest);
    }

    private static PortableAggregateValueMessageEffectData ReadPortableAggregateValueMessageEffectData(Reader r) => new(
        r.U64(),
        r.U64(),
        r.String()!,
        r.String());

    private static void WritePortableTemporalEffect(Writer w, PortableTemporalEffect v)
    {
        WritePortableRuntimeEventId(w, v.Id);
        w.U64(unchecked((ulong)v.Kind));
        w.U64(v.Round);
        w.U64(v.Value);
        WriteEdges(w, v.Dependencies);
        w.U64(v.Auxiliary);
        w.Bool(v.Shared is not null); if (v.Shared is not null) { WritePortableSharedEffectData(w, v.Shared!); }
        w.Bool(v.Message is not null); if (v.Message is not null) { WritePortableMessageEffectData(w, v.Message!); }
        w.Bool(v.Typed is not null); if (v.Typed is not null) { WritePortableTypedEventData(w, v.Typed!); }
        w.Bool(v.DesignationMessage is not null); if (v.DesignationMessage is not null) { WritePortableDesignationMessageEffectData(w, v.DesignationMessage!); }
        w.Bool(v.ReferentType is not null); if (v.ReferentType is not null) { w.U64(unchecked((ulong)v.ReferentType.Value)); }
        w.Bool(v.Aggregate is not null); if (v.Aggregate is not null) { WritePortableAggregateEffectData(w, v.Aggregate!); }
        w.Bool(v.AggregateMessage is not null); if (v.AggregateMessage is not null) { WritePortableAggregateMessageEffectData(w, v.AggregateMessage!); }
        w.Bool(v.AggregateValueMessage is not null); if (v.AggregateValueMessage is not null) { WritePortableAggregateValueMessageEffectData(w, v.AggregateValueMessage!); }
    }

    private static PortableTemporalEffect ReadPortableTemporalEffect(Reader r) => new(
        ReadPortableRuntimeEventId(r),
        unchecked((PortableTemporalEffectKind)r.U64()),
        r.U64(),
        r.U64(),
        ReadEdges(r),
        r.U64(),
        r.Bool() ? ReadPortableSharedEffectData(r) : (PortableSharedEffectData?)null,
        r.Bool() ? ReadPortableMessageEffectData(r) : (PortableMessageEffectData?)null,
        r.Bool() ? ReadPortableTypedEventData(r) : (PortableTypedEventData?)null,
        r.Bool() ? ReadPortableDesignationMessageEffectData(r) : (PortableDesignationMessageEffectData?)null,
        r.Bool() ? unchecked((PrimitiveType)r.U64()) : (PrimitiveType?)null,
        r.Bool() ? ReadPortableAggregateEffectData(r) : (PortableAggregateEffectData?)null,
        r.Bool() ? ReadPortableAggregateMessageEffectData(r) : (PortableAggregateMessageEffectData?)null,
        r.Bool() ? ReadPortableAggregateValueMessageEffectData(r) : (PortableAggregateValueMessageEffectData?)null);

    private static void WritePortablePublishedEvent(Writer w, PortablePublishedEvent v)
    {
        w.U64(v.CommitSequence);
        w.U64(v.LogicalTime);
        WritePortableRuntimeEventId(w, v.Id);
        w.Bool(v.Lifecycle is not null); if (v.Lifecycle is not null) { WritePortableLifecycleEvent(w, v.Lifecycle.Value); }
        w.Bool(v.Instruction is not null); if (v.Instruction is not null) { WritePortableRuntimeEvent(w, v.Instruction.Value); }
        w.Bool(v.Fault is not null); if (v.Fault is not null) { WritePortableRuntimeFault(w, v.Fault.Value); }
        w.Bool(v.Dependency is not null); if (v.Dependency is not null) { WritePortableRuntimeEventId(w, v.Dependency.Value); }
        w.Bool(v.Effect is not null); if (v.Effect is not null) { WritePortableTemporalEffect(w, v.Effect!); }
        w.U64(unchecked((ulong)v.Domain));
        w.Bool(v.Scalar is not null); if (v.Scalar is not null) { WritePortableScalarEventData(w, v.Scalar!); }
        w.Bool(v.Scope is not null); if (v.Scope is not null) { WritePortableObservedScopeEvent(w, v.Scope.Value); }
        w.U64((ulong)v.Visibility);
    }

    private static PortablePublishedEvent ReadPortablePublishedEvent(Reader r) => new(
        r.U64(),
        r.U64(),
        ReadPortableRuntimeEventId(r),
        r.Bool() ? ReadPortableLifecycleEvent(r) : (PortableLifecycleEvent?)null,
        r.Bool() ? ReadPortableRuntimeEvent(r) : (PortableRuntimeEvent?)null,
        r.Bool() ? ReadPortableRuntimeFault(r) : (PortableRuntimeFault?)null,
        r.Bool() ? ReadPortableRuntimeEventId(r) : (PortableRuntimeEventId?)null,
        r.Bool() ? ReadPortableTemporalEffect(r) : (PortableTemporalEffect?)null,
        unchecked((PortableEventDomain)r.U64()),
        r.Bool() ? ReadPortableScalarEventData(r) : (PortableScalarEventData?)null,
        r.Bool() ? ReadPortableObservedScopeEvent(r) : (PortableObservedScopeEvent?)null) { Visibility = (PortableEventVisibility)r.U64() };

}

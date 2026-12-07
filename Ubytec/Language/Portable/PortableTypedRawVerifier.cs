using System.Buffers.Binary;
using System.Text;
using Ubytec.Language.Operations;
using Ubytec.Language.Operations.Extended;
using Op = Ubytec.Language.Portable.PortableTypedOperation;
using static Ubytec.Language.Syntax.TypeSystem.Types;

namespace Ubytec.Language.Portable;

/// <summary>Independent structural preflight of typed section v16. Does not
/// instantiate instructions, types, paths or normalized executable plans.
/// Semantic admission still uses the shared typed flow/provenance verifier.
/// </summary>
internal static class PortableTypedRawVerifier
{
    internal const int MaxBytes = 16 * 1024 * 1024;
    internal const int MaxCells = 1_000_000;
    internal const int MaxInstructions = 100_000;
    internal const int MaxBindings = 4096;
    internal const int MaxTypes = 8192;
    private static readonly UTF8Encoding Utf8 = new(false, true);

    internal static void Verify(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length > MaxBytes) throw Invalid("Typed payload size limit.");
        var scan = new Cursor(bytes);
        uint version = scan.U32();
        if (version is not (PortableTypedBinary.Version or PortableTypedBinary.AuthorityVersion or PortableTypedBinary.SurrenderVersion or PortableTypedBinary.QueryVersion))
            throw Invalid("Unknown typed executable version.");
        if (PortableTypedBinary.HasAuthority(version)) _ = scan.Take(32);
        int entry = scan.I32();
        int functions = scan.Count(MaxInstructions, 22);
        if (functions == 0) throw Invalid("Empty typed module.");
        if (entry != -1) Index(entry, functions);
        int typeCount = scan.Count(MaxTypes, 10);
        if (typeCount == 0) throw Invalid("Empty typed type table.");
        Span<byte> used = stackalloc byte[(typeCount + 7) / 8];
        used.Clear();
        Span<byte> primitives = stackalloc byte[typeCount];
        Span<byte> depths = stackalloc byte[typeCount];
        int codeLeft = MaxInstructions, cellsLeft = MaxCells, edgesLeft = MaxCells;
        void Charge(ref int left, int amount)
        {
            if (amount > left) throw Invalid("Typed aggregate evidence limit.");
            left -= amount;
        }
        ReadOnlySpan<byte> previousType = default;
        for (int i = 0; i < typeCount; i++)
        {
            int length = scan.Count(PortableEntityTypeEntry.MaxEncodedSize, 1);
            var encoded = scan.Take(length);
            var type = TypeEntry(encoded);
            if (i > 0 && previousType.SequenceCompareTo(encoded) >= 0)
                throw Invalid("Typed type entries must be unique and sorted.");
            previousType = encoded;
            primitives[i] = (byte)type.Primitive;
            depths[i] = (byte)type.Depth;
            Charge(ref cellsLeft, type.Depth + 1);
        }
        if (primitives.Contains((byte)PrimitiveType.CustomType))
            PortableAggregateContractTable.VerifyRaw(scan.Take(scan.Count(PortableAggregateContractTable.MaxBytes, 1)));
        for (int f = 0; f < functions; f++)
        {
            int args = scan.I32();
            int bindings = scan.Count(MaxBindings, 4);
            if (args < 0 || args > bindings || f == entry && args != 0)
                throw Invalid("Invalid typed argument count.");
            Charge(ref cellsLeft, bindings + 1);
            var result = TypeReference(ref scan, primitives, depths, used, true, ref cellsLeft);
            if (f == entry && (result.Primitive == PrimitiveType.CustomType || result.Depth != 0)) throw Invalid("Invalid typed entry result.");
            for (int b = 0; b < bindings; b++) _ = TypeReference(ref scan, primitives, depths, used, false, ref cellsLeft);
            int length = scan.Count(codeLeft, 1);
            if (length == 0) throw Invalid("Empty typed function.");
            codeLeft -= length;
            for (int pc = 0; pc < length; pc++)
            {
                var (operation, opcode) = PortableTypedOpcodeCatalog.Resolve(scan.Identity());
                switch (operation)
                {
                    case Op.Nop: case Op.Evaluate: case Op.Store: case Op.StoreResult: case Op.IdentityEqual: case Op.IdentityNotEqual:
                    case Op.Return: case Op.Trap: case Op.Power:
                        break;
                    case Op.Pack: case Op.Project: case Op.SelectElement: case Op.SelectElementDynamic: case Op.SelectSubtree:
                        var aggregate = TypeReference(ref scan, primitives, depths, used, false, ref cellsLeft);
                        if (aggregate.Primitive != PrimitiveType.CustomType || aggregate.Depth != 0)
                            throw Invalid("Invalid aggregate operation type.");
                        if (operation is Op.Project or Op.SelectElement) Index(scan.I32(), PortableAggregateContract.MaxLeaves);
                        if (operation == Op.SelectSubtree) Index(scan.I32(), PortableAggregateContract.MaxSubtreeOrdinals);
                        break;
                    case Op.Push:
                        var type = TypeReference(ref scan, primitives, depths, used, false, ref cellsLeft);
                        if (type.Depth != 0 || type.Primitive == PrimitiveType.CustomType) throw Invalid("Invalid typed literal type.");
                        _ = scan.Take(8);
                        break;
                    case Op.CapabilityActive:
                        if (version != PortableTypedBinary.QueryVersion) throw Invalid("CAPABILITY_ACTIVE requires query profile.");
                        Index(scan.I32(), MaxInstructions); break;
                    case Op.Surrender:
                        if (version is not (PortableTypedBinary.SurrenderVersion or PortableTypedBinary.QueryVersion)) throw Invalid("SURRENDER requires authority opcode profile.");
                        Index(scan.I32(), MaxInstructions); break;
                    case Op.Designate:
                        Index(scan.I32(), bindings); break;
                    case Op.Initialize:
                        int binding = scan.I32();
                        Index(binding, bindings);
                        if (binding < args) throw Invalid("Cannot initialize argument binding.");
                        break;
                    case Op.Stack:
                        if (PortableTypedOpcodeCatalog.HasStackIndex(opcode) && scan.I32() < 0)
                            throw Invalid("Invalid typed stack index.");
                        break;
                    case Op.Scalar:
                        break;
                    case Op.SharedDesignate: case Op.SendDesignation: case Op.ReceiveDesignation: case Op.RetireDesignation: case Op.CreateDesignation: case Op.SendComponent: case Op.ReceiveComponent:
                        if (operation is not (Op.RetireDesignation or Op.CreateDesignation))
                            Index(scan.I32(), operation == Op.SharedDesignate ? 1024 : 128);
                        var designation = TypeReference(ref scan, primitives, depths, used, false, ref cellsLeft);
                        if ((designation.Primitive != PrimitiveType.CustomType && !PortableCallableTable.IsScalarSignatureType(designation.Primitive, 0, 1, false)) || designation.Depth != 1 || (operation is Op.SendComponent or Op.ReceiveComponent) && designation.Primitive != PrimitiveType.CustomType)
                            throw Invalid("Invalid typed common-medium designation descriptor.");
                        break;
                    case Op.SendAggregateValue: case Op.ReceiveAggregateValue:
                        Index(scan.I32(), 128);
                        var payload = TypeReference(ref scan, primitives, depths, used, false, ref cellsLeft);
                        if (payload.Primitive != PrimitiveType.CustomType || payload.Depth != 0)
                            throw Invalid("Invalid ordinary aggregate pipe descriptor.");
                        break;
                    case Op.SharedRead: case Op.SharedWrite: case Op.SharedAdd: case Op.SharedCompareExchange:
                        Index(scan.I32(), 1024); break;
                    case Op.Send: case Op.TryReceive: case Op.Receive:
                        Index(scan.I32(), 128); Scalar(scan.Byte(), false); break;
                    case Op.Call:
                        Index(scan.I32(), functions); break;
                    case Op.BranchFalse:
                        Index(scan.I32(), length); break;
                    case Op.Jump:
                        Index(scan.I32(), length);
                        int header = scan.I32();
                        if (header < -1 || header >= pc) throw Invalid("Invalid typed BLOCK completion header.");
                        break;
                    case Op.Select:
                        Index(scan.I32(), length);
                        int cases = scan.Count(MaxInstructions, 12);
                        Charge(ref edgesLeft, cases + 1);
                        for (int c = 0; c < cases; c++)
                        {
                            _ = scan.Take(8);
                            Index(scan.I32(), length);
                        }
                        break;
                    case Op.EnterBlock:
                        int inputs = scan.I32();
                        if (inputs < -1 || inputs > MaxBindings) throw Invalid("Invalid typed BLOCK input count.");
                        Charge(ref cellsLeft, Math.Max(inputs, 0));
                        for (int i = 0; i < inputs; i++) Scalar(scan.Byte(), false);
                        Scalar(scan.Byte(), true);
                        if (scan.Byte() > 1) throw Invalid("Invalid typed BLOCK checked flag.");
                        break;
                    default: throw Invalid("Unknown typed operation tag.");
                }
            }
            for (int b = 0; b < bindings; b++)
            {
                int owner = scan.I32();
                if (owner < -1 || owner == 0 || owner >= length || b < args && owner != -1)
                    throw Invalid("Invalid typed binding owner.");
            }
            int iterations = scan.Count(length, 4);
            int previous = 0;
            for (int i = 0; i < iterations; i++)
            {
                int region = scan.I32();
                if (region <= previous || region >= length) throw Invalid("Invalid typed iteration order.");
                previous = region;
            }
            for (int pc = 0; pc < length; pc++)
            {
                int depth = scan.Byte();
                if (depth >= 128 || pc == 0 && depth != 0) throw Invalid("Invalid typed lexical depth.");
                Charge(ref cellsLeft, depth + 1);
                int parent = 0;
                for (int i = 0; i < depth; i++)
                {
                    int region = scan.I32();
                    if (region <= parent || region > pc || region == pc && i != depth - 1)
                        throw Invalid("Invalid typed lexical path.");
                    parent = region;
                }
            }
        }
        int imports = scan.Count(functions, 22);
        int previousStub = -1;
        for (int i = 0; i < imports; i++)
        {
            int stub = scan.I32();
            Index(stub, functions);
            if (stub <= previousStub || stub == entry) throw Invalid("Invalid typed import order or entry.");
            previousStub = stub;
            scan.Name(); scan.Name();
            int access = scan.Count(MaxBindings, 1);
            Charge(ref cellsLeft, access + 1);
            for (int a = 0; a < access; a++)
                if (scan.Byte() > 3) throw Invalid("Invalid typed loan access flags.");
            int origins = scan.Count(64, 4);
            Charge(ref cellsLeft, origins);
            int previousOrigin = -1;
            for (int o = 0; o < origins; o++)
            {
                int origin = scan.I32();
                int argument = origin & ~PortableTypedModuleLinker.DerivedOriginFlag;
                if (origin <= previousOrigin || (uint)argument >= (uint)access)
                    throw Invalid("Invalid typed return origin.");
                previousOrigin = origin;
            }
        }
        int exports = scan.Count(MaxInstructions, 9);
        Charge(ref cellsLeft, exports);
        for (int i = 0; i < exports; i++)
        {
            scan.Name();
            Index(scan.I32(), functions);
        }
        int processes = scan.Count(128, 9);
        if (processes != 0)
        {
            if (entry != -1 || imports != 0) throw Invalid("Process batch must be closed and entryless.");
            for (int i = 0; i < processes; i++)
            {
                // ASCII identifier, checked without allocating source strings.
                int length = scan.Count(63, 1);
                var name = scan.Take(length);
                if (name.IsEmpty || !(Letter(name[0]) || name[0] == (byte)'_'))
                    throw Invalid("Invalid process alias.");
                foreach (byte ch in name)
                    if (!(Letter(ch) || ch == (byte)'_' || ch is >= (byte)'0' and <= (byte)'9'))
                        throw Invalid("Invalid process alias.");
                Index(scan.I32(), functions);
            }
            int media = scan.Count(128, 21);
            int resourcesLeft = 1024, grantsLeft = 131072, creatorsLeft = 16384, resolutionsLeft = 16384;
            for (int m = 0; m < media; m++)
            {
                Identifier(ref scan);
                int resources = scan.Count(resourcesLeft, 14);
                resourcesLeft -= resources;
                for (int i = 0; i < resources; i++)
                {
                    Identifier(ref scan);
                    byte primitive = scan.Byte(); Scalar(primitive, false);
                    ulong bits = BinaryPrimitives.ReadUInt64LittleEndian(scan.Take(8));
                    if (RuntimeCellOperand.Canonical((PrimitiveType)primitive, bits) != bits)
                        throw Invalid("Noncanonical initial scalar content.");
                }
                int grants = scan.Count(grantsLeft, 14);
                grantsLeft -= grants;
                int previousGrant = -1;
                for (int i = 0; i < grants; i++)
                {
                    int context = scan.I32(), slot = scan.I32();
                    Index(context, processes); Index(slot, 1024); Index(scan.I32(), resources);
                    int pair = context * 1024 + slot;
                    if (pair <= previousGrant) throw Invalid("Noncanonical process medium grant.");
                    previousGrant = pair;
                    byte rights = scan.Byte(), binder = scan.Byte();
                    if (rights > 15 || binder > 1 || (rights == 0 || (rights & 8) != 0) && binder == 0)
                        throw Invalid("Invalid process medium grant flags.");
                    if (binder == 1) Binder(ref scan);
                }
                int creators = scan.Count(creatorsLeft, 26);
                creatorsLeft -= creators;
                if (resources == 0 && creators == 0) throw Invalid("Empty process medium.");
                DynamicGrants(ref scan, creators, processes, true);
                int resolutions = scan.Count(resolutionsLeft, 22);
                resolutionsLeft -= resolutions;
                DynamicGrants(ref scan, resolutions, processes, false);
            }
            int edges = scan.Count(1024, 10);
            int previous = -1;
            for (int i = 0; i < edges; i++)
            {
                int source = scan.I32(), destination = scan.I32();
                Index(source, processes); Index(destination, processes);
                int pair = source * 128 + destination;
                if (source == destination || pair <= previous) throw Invalid("Noncanonical process relation.");
                previous = pair;
                byte primitive = scan.Byte();
                Scalar(primitive, false);
                byte kind = scan.Byte();
                if (kind > 2 || kind != 0 && media == 0)
                    throw Invalid("Invalid designation relation contract.");
                if (kind != 0) { Binder(ref scan); Binder(ref scan); }
            }
        }
        if (processes != 0 && primitives.Contains((byte)PrimitiveType.CustomType))
        {
            int aggregateCount = scan.Count(128, 24);
            int resourcesLeft = 1024, slotsLeft = 131072, contentLeft = PortableTemporalCoordinator.MaxAggregateLifetimeBytes;
            int creatorsLeft = 16384, receiversLeft = 16384, aggregateEdgesLeft = 1024, leafGrantsLeft = 131072;
            for (int m = 0; m < aggregateCount; m++)
            {
                int anchor = scan.I32();
                if (anchor < -1 || anchor >= 128) throw Invalid("Invalid aggregate medium anchor.");
                int resources = scan.Count(resourcesLeft, 41); resourcesLeft -= resources;
                for (int i = 0; i < resources; i++)
                {
                    Identifier(ref scan); _ = scan.Take(32);
                    int length = scan.Count(Math.Min(contentLeft, PortableAggregateContract.MaxLeaves * 8), 1);
                    if (length == 0 || length % 8 != 0) throw Invalid("Invalid aggregate initial content extent.");
                    _ = scan.Take(length); contentLeft -= length;
                }
                int slots = scan.Count(slotsLeft, 33); slotsLeft -= slots;
                int priorSlot = -1;
                for (int i = 0; i < slots; i++)
                {
                    int context = scan.I32(), slot = scan.I32();
                    Index(context, processes); Index(slot, 1024); Index(scan.I32(), resources);
                    int pair = context * 1024 + slot;
                    if (pair <= priorSlot) throw Invalid("Noncanonical aggregate slot.");
                    priorSlot = pair; Binder(ref scan);
                    if ((scan.Byte() & ~11) != 0) throw Invalid("Invalid aggregate slot rights.");
                    int leaves = scan.Count(Math.Min(leafGrantsLeft, 4096), 5); leafGrantsLeft -= leaves;
                    int priorLeaf = -1;
                    for (int j = 0; j < leaves; j++)
                    {
                        int leaf = scan.I32(); Index(leaf, PortableAggregateContract.MaxLeaves);
                        if (leaf <= priorLeaf || scan.Byte() is not (1 or 2 or 3)) throw Invalid("Noncanonical aggregate leaf grant.");
                        priorLeaf = leaf;
                    }
                }
                creatorsLeft -= AggregateGrants(ref scan, processes, true, creatorsLeft, ref leafGrantsLeft);
                receiversLeft -= AggregateGrants(ref scan, processes, false, receiversLeft, ref leafGrantsLeft);
                int count = scan.Count(aggregateEdgesLeft, 73), previous = -1; aggregateEdgesLeft -= count;
                for (int i = 0; i < count; i++)
                {
                    int source = scan.I32(), destination = scan.I32();
                    Index(source, processes); Index(destination, processes);
                    int pair = source * 128 + destination;
                    if (source == destination || pair <= previous) throw Invalid("Noncanonical aggregate edge.");
                    previous = pair;
                    Binder(ref scan); Binder(ref scan); _ = scan.Take(32);
                    if (scan.Byte() > 3) throw Invalid("Invalid aggregate edge mode.");
                }
            }
        }
        if (processes != 0 && primitives.Contains((byte)PrimitiveType.CustomType))
        {
            int valueCount = scan.Count(1024, 40), previousValue = -1;
            for (int i = 0; i < valueCount; i++)
            {
                int source = scan.I32(), destination = scan.I32();
                Index(source, processes); Index(destination, processes);
                int pair = source * 128 + destination;
                if (source == destination || pair <= previousValue) throw Invalid("Noncanonical aggregate value edge.");
                previousValue = pair;
                _ = scan.Take(32);
            }
        }
        var trusted = PortableTypedOpcodeCatalog.BindingFor(version);
        if (scan.I32() != trusted.Length || !scan.Take(trusted.Length).SequenceEqual(trusted))
            throw Invalid("Typed extension binding differs from trusted link.");
        if (!scan.End) throw Invalid("Trailing typed executable payload.");
        for (int i = 0; i < typeCount; i++)
            if ((used[i / 8] & (1 << (i % 8))) == 0) throw Invalid("Unused typed type table entry.");
    }

    // Independent structural scan: no semantic domain objects are allocated.
    private static (PrimitiveType Primitive, int Depth) TypeEntry(ReadOnlySpan<byte> t)
    {
        int depth = 0;
        while (!t.IsEmpty && t[0] is not (0 or 3))
        {
            if (++depth > 128) throw Invalid("Portable designation depth limit.");
            byte tag = t[0];
            t = t[1..];
            if (tag == 1) continue;
            if (tag != 2 || t.Length < 16) throw Invalid("Invalid portable designation layer.");
            bool nonzero = false;
            foreach (byte value in t[..16]) nonzero |= value != 0;
            if (!nonzero) throw Invalid("Empty common-medium binder.");
            t = t[16..];
        }
        if (t.Length == 33 && t[0] == 3) return (PrimitiveType.CustomType, depth);
        if (t.Length != 6 || t[0] != 0)
            throw Invalid("Invalid terminal typed entity entry.");
        var primitive = (PrimitiveType)t[1];
        uint modifiers = BinaryPrimitives.ReadUInt32LittleEndian(t[2..]);
        if (!PortableCallableTable.IsScalarSignatureType(primitive, modifiers, 1, depth == 0))
            throw Invalid("Invalid typed entity entry.");
        return (primitive, depth);
    }

    private static (PrimitiveType Primitive, int Depth) TypeReference(ref Cursor scan,
        scoped ReadOnlySpan<byte> primitives, scoped ReadOnlySpan<byte> depths,
        scoped Span<byte> used, bool allowVoid, ref int cells)
    {
        int index = scan.I32();
        Index(index, primitives.Length);
        used[index / 8] |= (byte)(1 << (index % 8));
        var primitive = (PrimitiveType)primitives[index];
        int depth = depths[index];
        if (!allowVoid && primitive == PrimitiveType.Void || depth > cells)
            throw Invalid("Invalid typed type reference.");
        cells -= depth;
        return (primitive, depth);
    }

    private static void Identifier(ref Cursor scan)
    {
        int length = scan.Count(63, 1);
        var name = scan.Take(length);
        if (name.IsEmpty || !(Letter(name[0]) || name[0] == (byte)'_'))
            throw Invalid("Invalid process medium identifier.");
        foreach (byte ch in name)
            if (!(Letter(ch) || ch == (byte)'_' || ch is >= (byte)'0' and <= (byte)'9'))
                throw Invalid("Invalid process medium identifier.");
    }

    private static void DynamicGrants(ref Cursor scan, int count, int contexts, bool creation)
    {
        int previousContext = -1;
        Guid previousBinder = Guid.Empty;
        int previousPrimitive = -1;
        for (int i = 0; i < count; i++)
        {
            int context = scan.I32(); Index(context, contexts);
            var binder = new Guid(scan.Take(16), bigEndian: true);
            byte primitive = scan.Byte(); Scalar(primitive, false);
            int binderOrder = binder.CompareTo(previousBinder);
            if (binder == Guid.Empty || context < previousContext ||
                context == previousContext && (binderOrder < 0 || binderOrder == 0 && primitive <= previousPrimitive) || scan.Byte() > 15)
                throw Invalid("Invalid or noncanonical dynamic medium grant.");
            if (creation && scan.I32() is < 1 or > 1024) throw Invalid("Invalid creation quota.");
            previousContext = context;
            previousBinder = binder;
            previousPrimitive = primitive;
        }
    }

    private static int AggregateGrants(ref Cursor scan, int processes, bool creation, int limit, ref int leafGrantsLeft)
    {
        int count = scan.Count(limit, creation ? 61 : 57);
        int priorContext = -1;
        Guid priorBinder = default;
        ReadOnlySpan<byte> priorContract = default;
        for (int i = 0; i < count; i++)
        {
            int context = scan.I32(); Index(context, processes);
            var binder = new Guid(scan.Take(16), bigEndian: true);
            var contract = scan.Take(32);
            if (binder == Guid.Empty || context < priorContext ||
                context == priorContext && (binder.CompareTo(priorBinder) < 0 ||
                    binder == priorBinder && priorContract.SequenceCompareTo(contract) >= 0))
                throw Invalid("Noncanonical aggregate authority.");
            if ((scan.Byte() & ~11) != 0) throw Invalid("Invalid aggregate rights.");
            if (creation && scan.I32() is < 1 or > 1024) throw Invalid("Invalid aggregate creation quota.");
            int leaves = scan.Count(Math.Min(leafGrantsLeft, 4096), 5); leafGrantsLeft -= leaves;
            int priorLeaf = -1;
            for (int j = 0; j < leaves; j++)
            {
                int leaf = scan.I32(); Index(leaf, PortableAggregateContract.MaxLeaves);
                if (leaf <= priorLeaf || scan.Byte() is not (1 or 2 or 3)) throw Invalid("Noncanonical dynamic aggregate leaf grant.");
                priorLeaf = leaf;
            }
            priorContext = context; priorBinder = binder; priorContract = contract;
        }
        return count;
    }

    private static void Binder(ref Cursor scan)
    {
        bool nonzero = false;
        foreach (byte value in scan.Take(16)) nonzero |= value != 0;
        if (!nonzero) throw Invalid("Empty process medium binder.");
    }

    private static bool Letter(byte ch) => ch is >= (byte)'A' and <= (byte)'Z' or >= (byte)'a' and <= (byte)'z';

    private static void Index(int index, int count)
    {
        if ((uint)index >= (uint)count) throw Invalid("Typed index outside admitted extent.");
    }

    private static void Scalar(byte primitive, bool allowVoid)
    {
        if (!PortableCallableTable.IsScalarSignatureType((PrimitiveType)primitive, 0, 1, allowVoid))
            throw Invalid("Invalid typed scalar primitive.");
    }

    private static InvalidDataException Invalid(string message) => new(message);

    private ref struct Cursor(ReadOnlySpan<byte> bytes)
    {
        private ReadOnlySpan<byte> remaining = bytes;
        internal bool End => remaining.IsEmpty;
        internal ReadOnlySpan<byte> Take(int n)
        {
            if (n < 0 || n > remaining.Length) throw Invalid("Truncated typed executable payload.");
            var taken = remaining[..n];
            remaining = remaining[n..];
            return taken;
        }
        internal byte Byte() => Take(1)[0];
        internal OpcodeId Identity()
        {
            int depth = 0;
            byte value;
            while ((value = Byte()) == 255)
                if (++depth > ExtendedOpcodeFactory.MAX_SUPPORTED_ESCAPE_DEPTH)
                    throw Invalid("Typed opcode depth limit.");
            if (depth == 0) return OpcodeId.Core(value);
            byte operation = Byte();
            if (operation == 255) throw Invalid("Reserved typed opcode byte.");
            return new(depth, value, operation);
        }
        internal void Name()
        {
            int length = Count(4096, 1);
            if (length == 0) throw Invalid("Empty typed boundary name.");
            try
            {
                if (Utf8.GetCharCount(Take(length)) > 1024)
                    throw Invalid("Typed boundary name limit.");
            }
            catch (DecoderFallbackException e) { throw new InvalidDataException("Invalid typed boundary UTF-8.", e); }
        }
        internal uint U32() => BinaryPrimitives.ReadUInt32LittleEndian(Take(4));
        internal int I32() => BinaryPrimitives.ReadInt32LittleEndian(Take(4));
        internal int Count(int limit, int minimum)
        {
            int n = I32();
            if (n < 0 || n > limit || (long)n * minimum > remaining.Length)
                throw Invalid("Invalid typed executable extent.");
            return n;
        }
    }
}

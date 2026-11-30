using System.Buffers.Binary;
using Ubytec.Language.Syntax.TypeSystem;
using static Ubytec.Language.Syntax.TypeSystem.Types;

namespace Ubytec.Language.Portable;

/// <summary>Canonical recursive scalar/designation type descriptor.
/// Outer layers precede their content: contextual tag 1, common-medium
/// tag 2 followed by a nominal binder in RFC byte order, and terminal
/// tag 0 followed by primitive and declaration modifiers. A binder is
/// not a runtime medium instance, location, or authority.</summary>
internal sealed record PortableEntityTypeEntry
{
    internal const int MinEncodedSize = 6;
    internal const int MaxDesignationDepth = 128;
    internal const int MaxEncodedSize = MinEncodedSize + MaxDesignationDepth * 17;
    internal sealed record Layer(EntityDomain Domain, Layer? Inner);
    internal PrimitiveType Primitive { get; }
    internal TypeModifiers Modifiers { get; }
    internal Layer? Domains { get; }
    internal int DesignationDepth { get; }
    internal bool HasCommonDomains { get; }
    internal bool IsDesignation => Domains is not null;
    internal bool IsScalarCell => !IsDesignation && Primitive != PrimitiveType.Void;

    internal PortableEntityTypeEntry(PrimitiveType primitive, TypeModifiers modifiers, int designationDepth)
        : this(primitive, modifiers, ContextualLayers(designationDepth)) { }

    internal PortableEntityTypeEntry(PrimitiveType primitive, TypeModifiers modifiers, Layer? domains)
    {
        int depth = 0;
        bool common = false;
        for (var layer = domains; layer is not null; layer = layer.Inner)
        {
            if (++depth > MaxDesignationDepth ||
                layer.Domain is not (EntityDomain.Contextual or EntityDomain.CommonMedium))
                throw new InvalidDataException("Invalid portable designation domain layers.");
            common |= layer.Domain is EntityDomain.CommonMedium;
        }
        if (!PortableCallableTable.IsScalarSignatureType(primitive, (uint)modifiers, 1, result: depth == 0))
            throw new InvalidDataException("Unsupported portable entity type.");
        Primitive = primitive;
        Modifiers = modifiers;
        Domains = domains;
        DesignationDepth = depth;
        HasCommonDomains = common;
    }

    private static Layer? ContextualLayers(int depth)
    {
        if (depth is < 0 or > MaxDesignationDepth)
            throw new InvalidDataException("Portable designation depth exceeds limit.");
        Layer? result = null;
        for (int i = 0; i < depth; i++) result = new(EntityDomain.Local, result);
        return result;
    }

    internal static PortableEntityTypeEntry FromDeclared(UType type)
    {
        if (type.FixedArraySize != 1)
            throw new InvalidDataException("Aggregate layout is not admitted by the scalar entity type codec.");
        if (type.DesignationDomains is null)
            return new(type.Type, type.Modifiers, type.DesignationDepth);
        Layer? Build(DesignationDomainLayer? layer) => layer is null ? null :
            new(layer.Binder is Guid binder ? new EntityDomain.CommonMedium(binder) : EntityDomain.Local, Build(layer.Inner));
        return new(type.Type, type.Modifiers, Build(type.DesignationDomains));
    }

    internal UType ToDeclared()
    {
        DesignationDomainLayer? Build(Layer? layer) => layer is null ? null :
            new(layer.Domain is EntityDomain.CommonMedium common ? common.Binder : null, Build(layer.Inner));
        return new(Primitive, Modifiers, designationDepth: DesignationDepth,
            designationDomains: HasCommonDomains ? Build(Domains) : null);
    }

    internal static PortableEntityTypeEntry FromSemantic(EntityType? type) => type switch
    {
        null => new(PrimitiveType.Void, TypeModifiers.None, 0),
        EntityType.Ordinary ordinary => FromDeclared(ordinary.Type),
        EntityType.Designation designation => FromSemantic(designation.Content).Designate(designation.Domain),
        _ => throw new InvalidDataException("Unsupported semantic operand type.")
    };

    internal EntityType ToEntityType()
    {
        if (Primitive == PrimitiveType.Void)
            throw new InvalidDataException("Void is a result contract, not an operand type.");
        EntityType Build(Layer? layer) => layer is null
            ? EntityType.FromDeclared(new UType(Primitive, Modifiers))
            : new EntityType.Designation(Build(layer.Inner), layer.Domain);
        return Build(Domains);
    }

    internal PortableEntityTypeEntry Designate(EntityDomain? domain = null)
    {
        if (Primitive == PrimitiveType.Void || DesignationDepth == MaxDesignationDepth)
            throw new InvalidDataException("Cannot designate this type.");
        return new(Primitive, Modifiers, new Layer(domain ?? EntityDomain.Local, Domains));
    }

    internal PortableEntityTypeEntry Evaluate()
    {
        if (Domains is null) throw new InvalidDataException("Evaluation requires a designation.");
        return new(Primitive, Modifiers, Domains.Inner);
    }

    internal byte[] Encode()
    {
        int size = MinEncodedSize;
        for (var layer = Domains; layer is not null; layer = layer.Inner)
            size += layer.Domain is EntityDomain.CommonMedium ? 17 : 1;
        var data = new byte[size];
        int offset = 0;
        for (var layer = Domains; layer is not null; layer = layer.Inner)
        {
            if (layer.Domain is EntityDomain.CommonMedium common)
            {
                data[offset++] = 2;
                if (!common.Binder.TryWriteBytes(data.AsSpan(offset, 16), bigEndian: true, out int written) || written != 16)
                    throw new InvalidDataException("Cannot encode common-medium binder.");
                offset += 16;
            }
            else data[offset++] = 1;
        }
        data[offset++] = 0;
        data[offset++] = (byte)Primitive;
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(offset), (uint)Modifiers);
        return data;
    }

    internal static PortableEntityTypeEntry Decode(ReadOnlySpan<byte> data)
    {
        if (data.Length is < MinEncodedSize or > MaxEncodedSize)
            throw new InvalidDataException("Invalid portable entity type extent.");
        var domains = new List<EntityDomain>();
        while (!data.IsEmpty && data[0] != 0)
        {
            if (domains.Count >= MaxDesignationDepth)
                throw new InvalidDataException("Portable designation depth exceeds limit.");
            byte tag = data[0];
            data = data[1..];
            if (tag == 1) domains.Add(EntityDomain.Local);
            else if (tag == 2 && data.Length >= 16)
            {
                var binder = new Guid(data[..16], bigEndian: true);
                if (binder == Guid.Empty) throw new InvalidDataException("Empty common-medium binder.");
                domains.Add(new EntityDomain.CommonMedium(binder));
                data = data[16..];
            }
            else throw new InvalidDataException("Unknown or truncated portable designation layer.");
        }
        if (data.Length != MinEncodedSize || data[0] != 0)
            throw new InvalidDataException("Invalid terminal portable entity type.");
        Layer? layers = null;
        for (int i = domains.Count - 1; i >= 0; i--) layers = new(domains[i], layers);
        return new((PrimitiveType)data[1],
            (TypeModifiers)BinaryPrimitives.ReadUInt32LittleEndian(data[2..]), layers);
    }
}

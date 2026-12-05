using Ubytec.Language.Exceptions;
using Ubytec.Language.Syntax.ExpressionFragments;
using Ubytec.Language.Syntax.TypeSystem;

namespace Ubytec.Language.Operations;

// Operation identity is independent of the authority's name or storage slot.
// Additional operations need explicit shape and execution contracts.
internal enum EntityAuthorityOperation { Read, Decrypt, Release }

/// <summary>Immutable declaration-level authority contract. Slot is an index
/// into an admitted authority bank, never a bearer token or scalar operand.
/// Matching the signature is necessary but does not grant runtime authority.</summary>
internal sealed record EntityAuthoritySignature
{
    internal uint Slot { get; }
    internal EntityAuthorityOperation Operation { get; }
    internal EntityType Subject { get; }
    internal EntityType Result { get; }

    internal EntityAuthoritySignature(uint slot, EntityAuthorityOperation operation,
        EntityType subject, EntityType result)
    {
        ArgumentNullException.ThrowIfNull(subject);
        ArgumentNullException.ThrowIfNull(result);
        bool valid = operation switch
        {
            EntityAuthorityOperation.Read => subject is EntityType.Designation designation && designation.Content == result,
            EntityAuthorityOperation.Decrypt => subject is EntityType.Ordinary && result is EntityType.Ordinary,
            EntityAuthorityOperation.Release => subject is EntityType.Ordinary ordinary &&
                result == subject && FunctionCode.IsCellType(ordinary.Type),
            _ => false
        };
        if (!valid) throw new SyntaxException(0xBAD08C, "Invalid authority operation signature.");
        Slot = slot;
        Operation = operation;
        Subject = subject;
        Result = result;
    }
}

// The typed subject can differ from the syntactic subject: Read consumes a
// designation and performs the mediated load. Release consumes a value but
// still needs exact runtime provenance, not just matching type or bits.
internal sealed record EntityAuthorityUse(EntityAuthoritySignature Signature, ScalarExpressionFragment Subject);

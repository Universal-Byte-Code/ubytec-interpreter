using Ubytec.Language.HighLevel.Interfaces;
using Ubytec.Language.Syntax.Scopes;
using Ubytec.Language.Syntax.TypeSystem;
using static Ubytec.Language.Syntax.TypeSystem.Types;

namespace Ubytec.Language.HighLevel
{
    // Argument inside a function
    /// <summary>Declared callable argument; not a runtime argument value or storage address.</summary>
    public readonly struct Argument : IUbytecHighLevelEntity
    {
        /// <summary>Name of the declaration.</summary>
        public string Name { get; }
        /// <summary>Declared Ubytec type.</summary>
        public UType Type { get; }
        /// <summary>Declared modifiers, subject to declaration validation.</summary>
        public TypeModifiers Modifiers { get; }
        /// <summary>Identifier of the declaration or declaration context; not a dynamic runtime identity.</summary>
        public Guid ID { get; }

        /// <summary>Construct and validate the argument declaration.</summary>
        public Argument(string name, UType type, Guid id, TypeModifiers modifiers = TypeModifiers.None)
        {
            Name= name;
            Type= type;
            Modifiers= modifiers;
            ID= id;
            Validate();
        }

        /// <summary>Validate argument name and frame-binding modifiers.</summary>
        public void Validate()
        {
            if (string.IsNullOrWhiteSpace(Name))
                throw new Exception("Argument name cannot be null or empty.");

            DeclarationModifiers.ValidateFrameBinding(Modifiers, $"Argument '{Name}'", argument: true);
        }

        /// <summary>Emit the legacy NASM argument offset label; does not allocate the argument.</summary>
        public string Compile(CompilationScopes scopes)
        {
            // Define a constant for this argument's stack offset label.
            // Actual allocation should occur once in the function prologue.
            var offsetLabel = $"arg_{Name}_{ID}_offset";
            return $"{offsetLabel} equ rsp  ; reference for argument {Name}";
        }
    }
}

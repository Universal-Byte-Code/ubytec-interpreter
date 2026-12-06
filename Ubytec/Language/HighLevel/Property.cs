using System.Text;
using Ubytec.Language.HighLevel.Interfaces;
using Ubytec.Language.Syntax.Scopes;
using Ubytec.Language.Syntax.Scopes.Contexts;
using Ubytec.Language.Syntax.TypeSystem;
using static Ubytec.Language.Syntax.TypeSystem.Types;

namespace Ubytec.Language.HighLevel
{
    /// <summary>High-level property declaration with typed accessor declarations.</summary>
    public readonly struct Property : IUbytecContextEntity
    {
        /// <summary>Name of the declaration.</summary>
        public string Name { get; }
        /// <summary>Declared Ubytec type.</summary>
        public UType Type { get; }
        /// <summary>Declared modifiers, subject to declaration validation.</summary>
        public TypeModifiers Modifiers { get; }
        /// <summary>Identifier of the declaration or declaration context; not a dynamic runtime identity.</summary>
        public Guid ID { get; }
        /// <summary>Accessor declarations associated with this property.</summary>
        public AccessorContext AccessorContext { get; }

        /// <summary>Construct and validate the property declaration.</summary>
        public Property(string name, UType type, AccessorContext accessorContext, Guid id, TypeModifiers modifiers = TypeModifiers.None)
        {
            Name = name;
            Type = type;
            Modifiers = modifiers;
            ID = id;
            AccessorContext = accessorContext;

            Validate();
        }

        /// <summary>Validate property modifiers and accessor declarations.</summary>
        public void Validate()
        {
            if (string.IsNullOrWhiteSpace(Name))
                throw new Exception("Property name cannot be null or empty.");

            if ((Modifiers & (TypeModifiers.Sealed | TypeModifiers.ReadOnly | TypeModifiers.Const)) != 0)
                throw new Exception($"Property '{Name}' has invalid modifiers: {Modifiers & (TypeModifiers.Sealed | TypeModifiers.ReadOnly | TypeModifiers.Const)}.");

            DeclarationModifiers.ValidateExclusive(Modifiers, $"Property '{Name}'");

            // Validación del contexto de acceso
            AccessorContext.Validate();
        }

        /// <summary>Emit the declaration through the legacy NASM compilation path using the supplied scopes.</summary>
        public string Compile(CompilationScopes scopes)
        {
            scopes.Push(new ScopeContext
            {
                StartLabel = $"prop_{Name}_{ID}_start",
                EndLabel   = $"prop_{Name}_{ID}_end",
                DeclaredByKeyword = "property"
            });
            try
            {
                Validate();
                var sb = new StringBuilder();

                sb.AppendLine($"{scopes.Peek().StartLabel}:");
                sb.AppendLine($"; Property: {Name} (ID: {ID}), Type: {Type}");
                sb.Append(AccessorContext.Compile(scopes));
                sb.AppendLine($"{scopes.Peek().EndLabel}:");
                return sb.ToString();
            }
            finally { scopes.Pop(); }
        }
    }
}

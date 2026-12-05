using Ubytec.Language.HighLevel.Interfaces;
using Ubytec.Language.Syntax.Scopes;
using Ubytec.Language.Syntax.TypeSystem;
using static Ubytec.Language.Syntax.TypeSystem.Types;

namespace Ubytec.Language.HighLevel
{
    /// <summary>High-level field declaration with a declared type and optional initial value.</summary>
    public readonly struct Field : IUbytecContextEntity
    {
        /// <summary>Name of the declaration.</summary>
        public string Name { get; }
        /// <summary>Optional declared initial value.</summary>
        public object? Value { get; }
        /// <summary>Declared Ubytec type.</summary>
        public UType Type { get; }
        /// <summary>Declared modifiers, subject to declaration validation.</summary>
        public TypeModifiers Modifiers { get; }
        /// <summary>Identifier of the declaration or declaration context; not a dynamic runtime identity.</summary>
        public Guid ID { get; }

        /// <summary>Construct and validate the field declaration.</summary>
        public Field(string name, UType type, Guid id, object? value, TypeModifiers modifiers = TypeModifiers.None)
        {
            Name = name;
            Type = type;
            Modifiers = modifiers;
            ID = id;
            Value = value;
            Validate();
        }

        /// <summary>Validate field name and permitted declaration modifiers.</summary>
        public void Validate()
        {
            if (string.IsNullOrWhiteSpace(Name))
                throw new Exception("Field name cannot be null or empty.");

            if ((Modifiers & (TypeModifiers.Virtual | TypeModifiers.Override | TypeModifiers.Abstract | TypeModifiers.Sealed)) != 0)
                throw new Exception($"Field '{Name}' cannot have modifiers: {Modifiers & (TypeModifiers.Virtual | TypeModifiers.Override | TypeModifiers.Abstract | TypeModifiers.Sealed)}");

            DeclarationModifiers.ValidateExclusive(Modifiers, $"Field '{Name}'");

            DeclarationModifiers.ValidateMutability(Modifiers, $"Field '{Name}'");
        }

        /// <summary>Emit the legacy NASM field storage declaration; rejects designation storage in this backend.</summary>
        public string Compile(CompilationScopes scopes)
        {
            if (Type.DesignationDepth != 0)
                throw new Ubytec.Language.Exceptions.SyntaxException(0xBAD06A,
                    "Designation field requires a reference-capable storage backend.");
            var label = $"{Name}_{ID}";

            if (Value is string s)
            {
                var esc = s.Replace("\"", "\\\"");
                return $"{label}: db \"{esc}\", 0";
            }

            string literal = Value switch
            {
                bool bo => bo ? "1" : "0",
                byte b => b.ToString(),
                sbyte sb => sb.ToString(),
                short sh => sh.ToString(),
                ushort us => us.ToString(),
                int i => i.ToString(),
                uint ui => ui.ToString(),
                long l => l.ToString(),
                ulong ul => ul.ToString(),
                float f => f.ToString("R"),
                double d => d.ToString("R"),
                decimal m => m.ToString(),
                char c => ((int)c).ToString(),
                _ => "0"
            };

            return Type.Type switch
            {
                PrimitiveType.Bool   or
                PrimitiveType.Char8  or
                PrimitiveType.SByte  or
                PrimitiveType.Byte => $"{label}: db {literal}",

                PrimitiveType.Int16  or
                PrimitiveType.UInt16 => $"{label}: dw {literal}",

                PrimitiveType.Int32  or
                PrimitiveType.UInt32  or
                PrimitiveType.Float32 => $"{label}: dd {literal}",

                PrimitiveType.Int64  or
                PrimitiveType.UInt64  or
                PrimitiveType.Float64 => $"{label}: dq {literal}",

                PrimitiveType.Int128 or
                PrimitiveType.UInt128 or
                PrimitiveType.Float128
                    => $"{label}: dq {literal}, 0",

                _ => $"{label}: dq {literal}"
            };
        }
    }
}

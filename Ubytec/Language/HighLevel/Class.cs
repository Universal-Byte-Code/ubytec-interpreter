using System.Text;
using Ubytec.Language.HighLevel.Interfaces;
using Ubytec.Language.Syntax.Scopes;
using Ubytec.Language.Syntax.Scopes.Contexts;
using Ubytec.Language.Syntax.TypeSystem;
using static Ubytec.Language.Syntax.TypeSystem.Types;

namespace Ubytec.Language.HighLevel
{
    /// <summary>High-level class declaration with members and nested type declarations.</summary>
    public readonly struct Class : IUbytecContextEntity
    {
        /// <summary>Name of the declaration.</summary>
        public string Name { get; }
        /// <summary>Identifier of the declaration or declaration context; not a dynamic runtime identity.</summary>
        public Guid ID { get; }
        /// <summary>Declared modifiers, subject to declaration validation.</summary>
        public TypeModifiers Modifiers { get; }
        /// <summary>Declared fields.</summary>
        public Field[] Fields { get; }
        /// <summary>Declared properties.</summary>
        public Property[] Properties { get; }
        /// <summary>Declared functions.</summary>
        public Func[] Functions { get; }
        /// <summary>Declared actions.</summary>
        public Action[] Actions { get; }
        /// <summary>Nested interface declarations.</summary>
        public Interface[] Interfaces { get; }
        /// <summary>Nested class declarations.</summary>
        public Class[] Classes { get; }
        /// <summary>Nested structure declarations.</summary>
        public Struct[] Structs { get; }
        /// <summary>Nested record declarations.</summary>
        public Record[] Records { get; }
        /// <summary>Nested enumeration declarations.</summary>
        public Enum[] Enums { get; }
        /// <summary>Optional local declaration context.</summary>
        public LocalContext? Locals { get; }
        /// <summary>Optional global declaration context.</summary>
        public GlobalContext? Globals { get; }

        /// <summary>Construct and validate the class declaration.</summary>
        public Class(string name, Field[] fields, Property[] properties, Func[] funcs, Action[] actions, Interface[] interfaces, Class[] classes, Struct[] structs, Record[] records, Enum[] enums, Guid id, LocalContext? locals = null, GlobalContext? globals = null, TypeModifiers modifiers = TypeModifiers.None)
        {
            Name= name;
            ID= id;
            Modifiers= modifiers;
            Fields= fields;
            Properties= properties;
            Functions= funcs;
            Actions= actions;
            Interfaces= interfaces;
            Classes= classes;
            Structs= structs;
            Records= records;
            Enums= enums;
            Locals= locals;
            Globals= globals;
            Validate();
        }

        /// <summary>Validate class and member modifiers, duplicate names and nested declarations.</summary>
        public void Validate()
        {
            var memberNames = new HashSet<string>();

            if (string.IsNullOrWhiteSpace(Name))
                throw new Exception("Class name cannot be null or empty.");

            // Validate class-level modifiers
            if (Modifiers.HasFlag(TypeModifiers.Const))
                throw new Exception($"Class '{Name}' cannot be const.");

            if (Modifiers.HasFlag(TypeModifiers.ReadOnly))
                throw new Exception($"Class '{Name}' cannot be readonly.");

            DeclarationModifiers.ValidateExclusive(Modifiers, $"Class '{Name}'");

            foreach (var member in Fields.Cast<IUbytecContextEntity>()
                .Concat(Properties.Cast<IUbytecContextEntity>())
                .Concat(Functions.Cast<IUbytecContextEntity>())
                .Concat(Actions.Cast<IUbytecContextEntity>()))
            {
                var memberModifiers = member.Modifiers;
                var name = member.Name;

                DeclarationModifiers.ValidateExclusive(memberModifiers, $"Member '{name}'");

                if (!memberNames.Add(name))
                    throw new Exception($"Duplicate member name '{name}' in class '{Name}'.");

                if (memberModifiers.HasFlag(TypeModifiers.Sealed))
                    throw new Exception($"Member '{name}' cannot be sealed.");

                if (memberModifiers.HasFlag(TypeModifiers.Abstract) && !Modifiers.HasFlag(TypeModifiers.Abstract))
                    throw new Exception($"Member '{name}' cannot be abstract because the containing class '{Name}' is not abstract.");

                if (memberModifiers.HasFlag(TypeModifiers.Virtual) && !Modifiers.HasFlag(TypeModifiers.Virtual) && !Modifiers.HasFlag(TypeModifiers.Abstract))
                    throw new Exception($"Member '{name}' cannot be virtual because the containing class '{Name}' is neither virtual nor abstract.");

                if (Modifiers.HasFlag(TypeModifiers.Abstract) &&
                    memberModifiers.HasFlag(TypeModifiers.Override) &&
                    !memberModifiers.HasFlag(TypeModifiers.Virtual))
                {
                    throw new Exception($"Member '{name}' cannot be override in an abstract class '{Name}' unless it is also virtual.");
                }

                DeclarationModifiers.ValidateMutability(memberModifiers, $"Member '{name}'");

                if (Modifiers.HasFlag(TypeModifiers.Abstract) &&
                    !memberModifiers.HasFlag(TypeModifiers.Abstract) &&
                    !memberModifiers.HasFlag(TypeModifiers.Virtual))
                {
                    throw new Exception($"Member '{name}' must be abstract or virtual because the containing class '{Name}' is abstract.");
                }

                if (Modifiers.HasFlag(TypeModifiers.Abstract) &&
                    (memberModifiers.HasFlag(TypeModifiers.Local) || memberModifiers.HasFlag(TypeModifiers.Global)))
                {
                    throw new Exception($"Member '{name}' cannot be local or global in an abstract class '{Name}'.");
                }
            }

            if (Modifiers.HasFlag(TypeModifiers.Abstract) && Modifiers.HasFlag(TypeModifiers.Sealed))
                throw new Exception($"Class '{Name}' cannot be both abstract and sealed.");

            // Recursive validation of sub-entities
            foreach (var f in Fields) f.Validate();
            foreach (var p in Properties) p.Validate();
            foreach (var fn in Functions) fn.Validate();
            foreach (var a in Actions) a.Validate();
            foreach (var i in Interfaces) i.Validate();
            foreach (var c in Classes) c.Validate();
            foreach (var s in Structs) s.Validate();
            foreach (var r in Records) r.Validate();
            foreach (var e in Enums) e.Validate();

            Locals?.Validate();
            Globals?.Validate();
        }

        /// <summary>Emit the declaration through the legacy NASM compilation path using the supplied scopes.</summary>
        public string Compile(CompilationScopes scopes)
        {
            scopes.Push(new ScopeContext { StartLabel = $"class_{Name}_{ID}_start", EndLabel = $"class_{Name}_{ID}_end", DeclaredByKeyword = "class" });
            try
            {
                Validate();
                var sb = new StringBuilder();

                sb.AppendLine($"{scopes.Peek().StartLabel}:");
                sb.AppendLine($"; Class: {Name} (ID: {ID})");
                sb.AppendLine();

                sb.AppendLine(Locals?.Compile(scopes));
                sb.AppendLine(Globals?.Compile(scopes));

                // Compile fields
                foreach (var field in Fields)
                    sb.AppendLine(field.Compile(scopes));

                // Compile properties as methods
                foreach (var prop in Properties)
                    sb.Append(prop.Compile(scopes)).AppendLine();

                // Compile functions
                foreach (var func in Functions)
                    sb.Append(func.Compile(scopes)).AppendLine();

                // Compile actions
                foreach (var action in Actions)
                    sb.Append(action.Compile(scopes)).AppendLine();

                // Compile nested types
                foreach (var nested in Classes)
                    sb.Append(nested.Compile(scopes)).AppendLine();
                foreach (var nested in Structs)
                    sb.Append(nested.Compile(scopes)).AppendLine();
                foreach (var nested in Records)
                    sb.Append(nested.Compile(scopes)).AppendLine();
                foreach (var nested in Enums)
                    sb.Append(nested.Compile(scopes)).AppendLine();

                sb.AppendLine($"; End of class {Name}");
                sb.AppendLine($"{scopes.Peek().EndLabel}:");

                return sb.ToString();
            }
            finally
            {
                scopes.Pop();
            }
        }
    }
}

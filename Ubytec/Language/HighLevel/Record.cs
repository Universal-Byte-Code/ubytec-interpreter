using System.Text;
using Ubytec.Language.HighLevel.Interfaces;
using Ubytec.Language.Syntax.Scopes;
using Ubytec.Language.Syntax.Scopes.Contexts;
using Ubytec.Language.Syntax.TypeSystem;
using static Ubytec.Language.Syntax.TypeSystem.Types;

namespace Ubytec.Language.HighLevel
{
    /// <summary>High-level record declaration with properties, callables and optional contexts.</summary>
    public readonly struct Record : IUbytecContextEntity
    {
        /// <summary>Name of the declaration.</summary>
        public string Name { get; }
        /// <summary>Identifier of the declaration or declaration context; not a dynamic runtime identity.</summary>
        public Guid ID { get; }
        /// <summary>Declared modifiers, subject to declaration validation.</summary>
        public TypeModifiers Modifiers { get; }
        /// <summary>Declared properties.</summary>
        public Property[] Properties { get; }
        /// <summary>Declared functions.</summary>
        public Func[] Functions { get; }
        /// <summary>Declared actions.</summary>
        public Action[] Actions { get; }
        /// <summary>Optional local declaration context.</summary>
        public LocalContext? Locals { get; }
        /// <summary>Optional global declaration context.</summary>
        public GlobalContext? Globals { get; }

        /// <summary>Construct and validate the record declaration.</summary>
        public Record(string name, Property[] properties, Func[] funcs, Action[] actions, Guid id,
                      LocalContext? locals = null, GlobalContext? globals = null,
                      TypeModifiers modifiers = TypeModifiers.None)
        {
            Name = name;
            ID = id;
            Modifiers = modifiers;
            Properties = properties;
            Functions = funcs;
            Actions = actions;
            Locals = locals;
            Globals = globals;
            Validate();
        }

        /// <summary>Validate record modifiers and member declarations, including unique names.</summary>
        public void Validate()
        {
            if (string.IsNullOrWhiteSpace(Name))
                throw new Exception("Record name cannot be null or empty.");

            if ((Modifiers & (TypeModifiers.Abstract | TypeModifiers.Virtual | TypeModifiers.Sealed | TypeModifiers.Override)) != 0)
                throw new Exception($"Record '{Name}' cannot be abstract, virtual, sealed, or override.");

            DeclarationModifiers.ValidateExclusive(Modifiers, $"Record '{Name}'");

            var memberNames = new HashSet<string>();

            foreach (var p in Properties)
            {
                if (!memberNames.Add(p.Name))
                    throw new Exception($"Duplicate property name '{p.Name}' in record '{Name}'.");
                p.Validate();
            }

            foreach (var f in Functions)
            {
                if (!memberNames.Add(f.Name))
                    throw new Exception($"Duplicate function name '{f.Name}' in record '{Name}'.");
                f.Validate();
            }

            foreach (var a in Actions)
            {
                if (!memberNames.Add(a.Name))
                    throw new Exception($"Duplicate action name '{a.Name}' in record '{Name}'.");
                a.Validate();
            }

            Locals?.Validate();
            Globals?.Validate();
        }

        /// <summary>Emit the declaration through the legacy NASM compilation path using the supplied scopes.</summary>
        public string Compile(CompilationScopes scopes)
        {
            scopes.Push(new ScopeContext
            {
                StartLabel = $"record_{Name}_{ID}_start",
                EndLabel   = $"record_{Name}_{ID}_end",
                DeclaredByKeyword = "record"
            });
            try
            {
                Validate();
                var sb = new StringBuilder();

                sb.AppendLine($"{scopes.Peek().StartLabel}:");
                sb.AppendLine($"; Record: {Name} (ID: {ID})");

                // Compile properties
                foreach (var prop in Properties)
                    sb.Append(prop.Compile(scopes)).AppendLine();

                // Compile functions
                foreach (var func in Functions)
                    sb.Append(func.Compile(scopes)).AppendLine();

                // Compile actions
                foreach (var action in Actions)
                    sb.Append(action.Compile(scopes)).AppendLine();

                // Compile contexts
                sb.Append(Locals?.Compile(scopes));
                sb.Append(Globals?.Compile(scopes));

                sb.AppendLine($"; End of record {Name}");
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

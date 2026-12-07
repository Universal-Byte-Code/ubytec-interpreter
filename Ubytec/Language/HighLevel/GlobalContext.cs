using System.Text;
using Ubytec.Language.HighLevel.Interfaces;
using Ubytec.Language.Syntax.Scopes;
using Ubytec.Language.Syntax.Scopes.Contexts;

namespace Ubytec.Language.HighLevel
{
    /// <summary>Declaration group for global fields, properties and callables.</summary>
    public readonly struct GlobalContext : IUbytecHighLevelEntity
    {
        /// <summary>Declared fields.</summary>
        public Field[] Fields { get; }
        /// <summary>Declared properties.</summary>
        public Property[] Properties { get; }
        /// <summary>Declared functions.</summary>
        public Func[] Functions { get; }
        /// <summary>Declared actions.</summary>
        public Action[] Actions { get; }
        /// <summary>Identifier of the declaration or declaration context; not a dynamic runtime identity.</summary>
        public Guid ID { get; }

        /// <summary>Construct and validate the global context declaration.</summary>
        public GlobalContext(Field[] fields, Property[] properties, Func[] funcs, Action[] actions, Guid id)
        {
            Fields= fields;
            Properties= properties;
            Functions= funcs;
            Actions= actions;
            ID= id;
            Validate();
        }

        /// <summary>Validate uniqueness and validity of declared global members.</summary>
        public void Validate()
        {
            var memberNames = new HashSet<string>();

            void Add(string name, string kind)
            {
                if (!memberNames.Add(name))
                    throw new Exception($"Duplicate {kind} name '{name}' in GlobalContext.");
            }

            foreach (var f in Fields)
            {
                Add(f.Name, "field");
                f.Validate();
            }

            foreach (var p in Properties)
            {
                Add(p.Name, "property");
                p.Validate();
            }

            foreach (var fn in Functions)
            {
                Add(fn.Name, "function");
                fn.Validate();
            }

            foreach (var a in Actions)
            {
                Add(a.Name, "action");
                a.Validate();
            }
        }

        /// <summary>Emit the declaration through the legacy NASM compilation path using the supplied scopes.</summary>
        public string Compile(CompilationScopes scopes)
        {
            // Push global scope
            scopes.Push(new ScopeContext
            {
                StartLabel        = $"global_{ID}_start",
                EndLabel          = $"global_{ID}_end",
                DeclaredByKeyword = "global"
            });

            try
            {
                Validate();
                var sb = new StringBuilder();
                sb.AppendLine($"{scopes.Peek().StartLabel}:");
                sb.AppendLine($"; GlobalContext ID: {ID}");

                sb.AppendLine("section .data");
                foreach (var f in Fields)
                {
                    sb.AppendLine(f.Compile(scopes));
                }

                sb.AppendLine();
                sb.AppendLine("section .bss");
                foreach (var p in Properties)
                {
                    sb.AppendLine(p.Compile(scopes));
                }

                sb.AppendLine();
                sb.AppendLine("section .text");
                foreach (var fn in Functions)
                    sb.Append(fn.Compile(scopes)).AppendLine();
                foreach (var a in Actions)
                    sb.Append(a.Compile(scopes)).AppendLine();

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

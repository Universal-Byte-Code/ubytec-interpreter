using System.Text;
using Ubytec.Language.AST;
using Ubytec.Language.HighLevel.Interfaces;
using Ubytec.Language.Syntax.Model;
using Ubytec.Language.Syntax.Scopes;
using Ubytec.Language.Syntax.Scopes.Contexts;
using Ubytec.Language.Syntax.TypeSystem;
using static Ubytec.Language.Syntax.TypeSystem.Types;

namespace Ubytec.Language.HighLevel
{
    /// <summary>High-level callable declaration with a void result.</summary>
    public readonly struct Action : IUbytecContextEntity
    {
        /// <summary>Name of the declaration.</summary>
        public string Name { get; }
        /// <summary>Identifier of the declaration or declaration context; not a dynamic runtime identity.</summary>
        public Guid ID { get; }
        /// <summary>Declared modifiers, subject to declaration validation.</summary>
        public TypeModifiers Modifiers { get; }
        /// <summary>Ordered argument declarations.</summary>
        public Argument[] Arguments { get; }
        /// <summary>Optional local declaration context.</summary>
        public LocalContext? Locals { get; }
        /// <summary>Optional syntax representation of the callable body.</summary>
        public SyntaxSentence? Definition { get; }

        /// <summary>Construct and validate the action declaration.</summary>
        public Action(string name, Guid id, Argument[]? arguments = null, LocalContext? locals = null,TypeModifiers modifiers = TypeModifiers.None, SyntaxSentence? definitionSentence = null)
        {
            Name= name;
            ID= id;
            Modifiers= modifiers;
            Arguments= arguments ?? [];
            Locals= locals;
            Definition= definitionSentence;
            Validate();
        }

        /// <summary>Validate action modifiers, body presence, argument names and local declarations.</summary>
        public void Validate()
        {
            if (string.IsNullOrWhiteSpace(Name))
                throw new Exception("Action name cannot be null or empty.");

            if ((Modifiers & (TypeModifiers.Const | TypeModifiers.Sealed)) != 0)
                throw new Exception($"Action '{Name}' cannot have modifiers: const or sealed.");

            DeclarationModifiers.ValidateExclusive(Modifiers, $"Action '{Name}'");

            if (Modifiers.HasFlag(TypeModifiers.Abstract) && Definition is not null)
                throw new Exception($"Action '{Name}' is abstract and should not have a body.");

            if (!Modifiers.HasFlag(TypeModifiers.Abstract) && Definition is null)
                throw new Exception($"Action '{Name}' must have a definition unless it is abstract.");

            var argumentNames = new HashSet<string>();
            foreach (var arg in Arguments)
            {
                if (!argumentNames.Add(arg.Name))
                    throw new Exception($"Duplicate argument name '{arg.Name}' in action '{Name}'.");
                arg.Validate();
            }

            Locals?.Validate();
        }

        /// <summary>Validate and delegate to the native function emitter with a void result.</summary>
        public string Compile(CompilationScopes scopes)
        {
            Validate();
            return Ubytec.Language.Operations.FunctionEmitter.Compile(Name, ID, "action", Arguments, Locals, Definition, new UType(PrimitiveType.Void), scopes);
        }
    }
}

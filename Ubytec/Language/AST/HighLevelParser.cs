using Ubytec.Language.Syntax.Scopes;
using Ubytec.Language.HighLevel;
using Ubytec.Language.Syntax.Model;
using static Ubytec.Language.Syntax.TypeSystem.Types;
using Action = Ubytec.Language.HighLevel.Action;
using Enum = Ubytec.Language.HighLevel.Enum;

namespace Ubytec.Language.AST;
using static Ubytec.Language.Tools.SyntaxTokenScopeHelper;

/// <summary>Parse high-level Ubytec token sequences into declaration models.</summary>
public static partial class HighLevelParser
{
    // ──────────────────────────  private state  ──────────────────────────

    /*──────────────────────────  PUBLIC  ──────────────────────────*/
    /// <summary>
    /// 
    /// </summary>
    /// <param name="tokens"></param>
    /// <returns></returns>
    public static (Module module, ParseError[] errors) ParseModule(SyntaxToken[] tokens)
    {
        return new Parser().Parse(tokens);
    }

    private sealed class Parser
    {
    private readonly List<ParseError> _errors = [];
    private readonly Stack<TypeScope> _types = new();

    internal (Module module, ParseError[] errors) Parse(SyntaxToken[] tokens)
    {
        var idx = 0;
        var mod = ParseModuleInternal(tokens, ref idx);
        return (mod, [.. _errors]);
    }

    private sealed class TypeScope(string path, Dictionary<string, (string Kind, Guid Id)> declarations)
    {
        internal string Path { get; } = path;
        internal Dictionary<string, (string Kind, Guid Id)> Declarations { get; } = declarations;
    }

    private sealed class ScopeLease(Stack<TypeScope> scopes) : IDisposable
    {
        public void Dispose() => scopes.Pop();
    }

    // Predeclare only immediate members of this module/class body. Declarations
    // in child bodies never enter the parent namespace. Use lexical token scopes,
    // not a regex over arbitrary source text.
    private IDisposable EnterTypeScope(SyntaxToken[] tokens, int start, string path)
    {
        var declarations = new Dictionary<string, (string Kind, Guid Id)>(StringComparer.Ordinal);
        int depth = 0;
        for (int index = start; index < tokens.Length; index++)
        {
            var token = tokens[index];
            if (token.Scopes.DataSource.Any(s => s.StartsWith("comment.", StringComparison.Ordinal) ||
                s.StartsWith("string.", StringComparison.Ordinal))) continue;
            if (token.Source == "{" && token.Scopes.DataSource.Contains(MetaBlock)) { depth++; continue; }
            if (token.Source == "}" && token.Scopes.DataSource.Contains(MetaBlock))
            {
                if (depth == 0) break;
                depth--;
                continue;
            }
            if (depth != 0) continue;
            string? kind = token.Scopes.DataSource.Contains(EntityNameTypeClass) ? "class" :
                token.Scopes.DataSource.Contains(EntityNameTypeStruct) ? "struct" :
                token.Scopes.DataSource.Contains(EntityNameTypeRecord) ? "record" :
                token.Scopes.DataSource.Contains(EntityNameTypeInterface) ? "interface" :
                token.Scopes.DataSource.Contains(EntityNameTypeEnum) ? "enum" : null;
            if (kind is null) continue;
            var id = SemanticIdentity.DeriveId(SemanticIdentity.Key(path, kind, token.Source));
            if (!declarations.TryAdd(token.Source, (kind, id)))
                throw new FormatException($"Duplicate nominal declaration '{token.Source}'.");
        }
        _types.Push(new(path, declarations));
        return new ScopeLease(_types);
    }

    private Guid ResolveType(string name)
    {
        if (LexicalLookup.TryResolveOwned(_types,
            scope => (IReadOnlyDictionary<string, (string Kind, Guid Id)>)scope.Declarations,
            name, out var resolved) &&
            ContextualAccess.Allows(ContextAccessRule.LexicalDeclaration,
                new(InLexicalOwner: _types.Contains(resolved.Owner))))
            return resolved.Target.Id;
        throw new Ubytec.Language.Exceptions.SyntaxException(0xBAD06A, $"Unknown nominal type '{name}' in the current lexical context.");
    }

    private Guid DeclarationId(string name, string kind)
    {
        if (!LexicalLookup.TryResolveExact(_types.Peek().Declarations, name, out var declaration) || declaration.Kind != kind)
            throw new FormatException($"Nominal declaration '{name}' was not indexed in its lexical context.");
        return declaration.Id;
    }


    private Module ParseModuleInternal(SyntaxToken[] toks, ref int i)
    {
        /* 0 .  read optional modifiers (only “global” is legal) */
        var mods = ParseModifierFlags(toks, ref i);
        if ((mods & ~TypeModifiers.Global) != 0)
            _errors.Add(new ParseError(toks[i].Line, "module",
                "Only the 'global' modifier is allowed on a module."));

        /* 1 .  keyword “module” + header */
        Consume(toks, ref i, KeywordControl, "module");
        var header = ParseHeaderArguments(toks, ref i);

        var name = header["name"];
        var version = header["version"];
        var author = header["author"];
        var requires = header.TryGetValue("requires", out var rv)
                     ? rv.Trim('[', ']')
                         .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                     : [];

        Consume(toks, ref i, MetaBlock, "{");
        string path = _types.Count == 0 ? SemanticIdentity.Key("module", name, version) :
            SemanticIdentity.Key(_types.Peek().Path, "module", name, version);
        using var typeScope = EnterTypeScope(toks, i, path);

        /* containers */
        var fields = new List<Field>();
        var props = new List<Property>();
        var funcs = new List<Func>();
        var actions = new List<Action>();
        var ifaces = new List<Interface>();
        var classes = new List<Class>();
        var structs = new List<Struct>();
        var records = new List<Record>();
        var enums = new List<Enum>();
        var subMods = new List<Module>();

        LocalContext? localCtx = null;
        GlobalContext? globalCtx = null;

        while (!LookAhead(toks, i, MetaBlock, "}"))
        {
            if (toks.Length <= i) throw new FormatException("Module body is missing its closing brace.");
            if (TryReadContext(toks, ref i, ref localCtx, ref globalCtx)) continue;

            if (TryConsumeDeclarationPrefix(toks, ref i, "func", out var funcMods))
            { funcs.Add(ParseFunc(toks, ref i, funcMods)); continue; }

            if (TryConsumeDeclarationPrefix(toks, ref i, "action", out var actionMods))
            { actions.Add(ParseAction(toks, ref i, actionMods)); continue; }

            if (TryConsumeDeclarationPrefix(toks, ref i, "class", out var classMods))
            { classes.Add(ParseClass(toks, ref i, classMods)); continue; }

            if (TryConsumeDeclarationPrefix(toks, ref i, "struct", out var structMods))
            { structs.Add(ParseStruct(toks, ref i, structMods)); continue; }

            if (TryConsumeDeclarationPrefix(toks, ref i, "record", out var recordMods, allowTypePrefix: true))
            { records.Add(ParseRecord(toks, ref i, recordMods)); continue; }

            if (TryConsumeDeclarationPrefix(toks, ref i, "interface", out var interfaceMods))
            { ifaces.Add(ParseInterface(toks, ref i, interfaceMods)); continue; }

            if (TryConsumeDeclarationPrefix(toks, ref i, "enum", out var enumMods))
            { enums.Add(ParseEnum(toks, ref i, enumMods)); continue; }

            if (TryConsumeDeclarationPrefix(toks, ref i, "field", out var fieldMods))
            { fields.Add(ParseField(toks, ref i, fieldMods)); continue; }

            int modulePrefix = i;
            _ = ParseModifierFlags(toks, ref modulePrefix);
            if (LookAhead(toks, modulePrefix, KeywordControl, "module"))
            { subMods.Add(ParseModuleInternal(toks, ref i)); continue; }

            if (TryBeginTypedDeclaration(toks, ref i, out var propertyMods))
            { props.Add(ParseProperty(toks, ref i, propertyMods)); continue; }

            i++;   // skip comments / whitespace / unknown
        }

        Consume(toks, ref i, MetaBlock, "}");

        /* build & return */
        return new Module(
            name, version, requires, author,
            [.. fields], [.. props], [.. funcs], [.. actions],
            [.. ifaces], [.. classes], [.. structs], [.. records],
            [.. enums], [.. subMods],
            id: Guid.NewGuid(),
            localContext: localCtx,
            globalContext: globalCtx,
            modifiers: mods
        );
    }


    /*──────────────────────  GLOBAL / LOCAL  ─────────────────────*/

    // Context cardinality is syntax, not a different declaration grammar.
    private sealed class ContextMembers
    {
        internal List<Field> Fields { get; } = [];
        internal List<Property> Properties { get; } = [];
        internal List<Variable> Variables { get; } = [];
        internal List<Func> Functions { get; } = [];
        internal List<Action> Actions { get; } = [];
    }

    private ContextMembers ParseContext(SyntaxToken[] t, ref int i, string keyword)
    {
        bool local = keyword == "local";
        if (local && IsLocalCallableDeclaration(t, i))
        {
            var nested = new ContextMembers();
            if (TryConsumeDeclarationPrefix(t, ref i, "func", out var functionFlags))
                nested.Functions.Add(ParseFunc(t, ref i, functionFlags));
            else if (TryConsumeDeclarationPrefix(t, ref i, "action", out var actionFlags))
                nested.Actions.Add(ParseAction(t, ref i, actionFlags));
            return nested;
        }
        int probe = i;
        if (local && TryBeginTypedDeclaration(t, ref probe, out var shorthandFlags) &&
            shorthandFlags.HasFlag(TypeModifiers.Local))
        {
            DeclarationModifiers.ValidateExclusive(shorthandFlags, "Local variable");
            var shorthand = new ContextMembers();
            i = probe;
            shorthand.Variables.Add(ParseVariable(t, ref i, shorthandFlags & ~TypeModifiers.Local));
            if (LookAhead(t, i, PunctuationSemicolon, ";"))
                Consume(t, ref i, PunctuationSemicolon, ";");
            return shorthand;
        }
        Consume(t, ref i, StorageModifier, keyword);
        bool grouped = LookAhead(t, i, MetaBlock, "{");
        if (grouped) Consume(t, ref i, MetaBlock, "{");
        var members = new ContextMembers();
        while (true)
        {
            SkipTrivia(t, ref i);
            if (grouped && LookAhead(t, i, MetaBlock, "}"))
            {
                Consume(t, ref i, MetaBlock, "}");
                break;
            }
            if (i >= t.Length)
                throw new FormatException($"Unclosed or missing {keyword} context declaration.");
            if (grouped && LookAhead(t, i, PunctuationSemicolon, ";"))
            {
                Consume(t, ref i, PunctuationSemicolon, ";");
                continue;
            }

            if (!local && TryConsumeDeclarationPrefix(t, ref i, "field", out var fieldMods))
                members.Fields.Add(ParseField(t, ref i, fieldMods));
            else if (TryConsumeDeclarationPrefix(t, ref i, "func", out var funcMods))
                members.Functions.Add(ParseFunc(t, ref i, funcMods));
            else if (TryConsumeDeclarationPrefix(t, ref i, "action", out var actionMods))
                members.Actions.Add(ParseAction(t, ref i, actionMods));
            else if (TryBeginTypedDeclaration(t, ref i, out var typedMods))
            {
                if (local) members.Variables.Add(ParseVariable(t, ref i, typedMods));
                else members.Properties.Add(ParseProperty(t, ref i, typedMods));
            }
            else
                throw new FormatException($"Invalid declaration '{t[i].Source}' in {keyword} context (line {t[i].Line + 1}).");
            if (!grouped) break;
        }
        if (LookAhead(t, i, PunctuationSemicolon, ";"))
            Consume(t, ref i, PunctuationSemicolon, ";");
        return members;
    }

    private bool TryReadContext(SyntaxToken[] t, ref int i,
        ref LocalContext? localContext, ref GlobalContext? globalContext, bool allowGlobal = true)
    {
        if (IsContextDeclaration(t, i, "local") ||
            !allowGlobal && IsLocalCallableDeclaration(t, i))
        {
            var members = ParseContext(t, ref i, "local");
            localContext = new LocalContext(
                [.. (localContext?.Variables ?? []), .. members.Variables],
                [.. (localContext?.Functions ?? []), .. members.Functions],
                [.. (localContext?.Actions ?? []), .. members.Actions],
                localContext?.ID ?? Guid.NewGuid());
            return true;
        }
        if (allowGlobal && IsContextDeclaration(t, i, "global"))
        {
            var members = ParseContext(t, ref i, "global");
            globalContext = new GlobalContext(
                [.. (globalContext?.Fields ?? []), .. members.Fields],
                [.. (globalContext?.Properties ?? []), .. members.Properties],
                [.. (globalContext?.Functions ?? []), .. members.Functions],
                [.. (globalContext?.Actions ?? []), .. members.Actions],
                globalContext?.ID ?? Guid.NewGuid());
            return true;
        }
        return false;
    }

    /*──────────────────────  SINGLE-LINE DECLS  ───────────────────*/
    /* ─────────── FIELD ───────────────────────────────────────────── */
    // Contract: the caller consumed modifiers + "field"; i points at the field type.
    private (UType Type, SyntaxToken Name) ReadTypedName(SyntaxToken[] t, ref int i, System.Func<string, bool> nameScope)
    {
        ConsumeType(t, ref i, out var type);
        return (type, Consume(t, ref i, nameScope));
    }

    private string? ReadLiteralInitializer(SyntaxToken[] t, ref int i, SyntaxToken name)
    {
        int cursor = i;
        SkipTrivia(t, ref cursor);
        if (cursor >= t.Length || t[cursor].Line != name.Line) return null;
        string prefix = "";
        if (t[cursor].Source is "+" or "-")
        {
            prefix = t[cursor++].Source;
            SkipTrivia(t, ref cursor);
        }
        if (cursor >= t.Length || t[cursor].Line != name.Line ||
            !t[cursor].Scopes.DataSource.Any(s => s.StartsWith("constant.") || s.StartsWith("string.quoted.single.")))
        {
            if (prefix.Length != 0) throw new FormatException("Expected a signed literal initializer.");
            return null;
        }
        i = cursor + 1;
        return prefix + t[cursor].Source;
    }

    private Field ParseField(SyntaxToken[] t, ref int i, TypeModifiers mods)
    {
        var (type, name) = ReadTypedName(t, ref i, scope => scope == EntityNameField);
        return new Field(name.Source, type, Guid.NewGuid(), ReadLiteralInitializer(t, ref i, name), mods);
    }

    private Variable ParseVariable(SyntaxToken[] t, ref int i, TypeModifiers mods)
    {
        var (type, name) = ReadTypedName(t, ref i, scope => scope == EntityNameVarExplicit);
        return new Variable(name.Source, type, Guid.NewGuid(), mods, ReadLiteralInitializer(t, ref i, name));
    }

    /* ─────────── PROPERTY ─────────────────────────────────────── */
    // Contract: the caller consumed modifiers; i points at the property type.
    private Property ParseProperty(SyntaxToken[] t, ref int i, TypeModifiers mods)
    {
        /* 1.  type  +  identifier */
        var (ut, nameTok) = ReadTypedName(t, ref i, scope => scope == EntityNameVarExplicit);

        /* 2.  check for an accessor body “{ … }”  */
        var accessorFuncs = new List<Func>();

        if (LookAhead(t, i, MetaBlock, "{"))
        {
            Consume(t, ref i, MetaBlock, "{");

            while (!LookAhead(t, i, MetaBlock, "}"))
            {
                if (i >= t.Length) throw new FormatException("Property body is missing its closing brace.");
                /* only ‘func …’ is allowed inside a property body
                   and the function name must be get / set / init           */
                if (TryConsumeDeclarationPrefix(t, ref i, "func", out var accessorMods))
                {
                    var fn = ParseFunc(t, ref i, accessorMods);

                    var n = fn.Name.ToLowerInvariant();
                    if (n is not ("get" or "set" or "init"))
                        _errors.Add(new ParseError(
                            t[i].Line, "property",
                            $"Invalid accessor '{fn.Name}' inside property '{nameTok.Source}'. " +
                            "Expected 'get', 'set', or 'init'."));

                    accessorFuncs.Add(fn);
                    continue;
                }

                /* anything else (comment/whitespace) */
                i++;
            }

            Consume(t, ref i, MetaBlock, "}");   // closing brace
        }

        /* 3.  build AccessorContext (will self-validate) */
        var accCtx = new AccessorContext(
                         [.. accessorFuncs],
                         Guid.NewGuid(),
                         ut);

        /* 4.  final Property */
        return new Property(
                   nameTok.Source,
                   ut,
                   accCtx,
                   Guid.NewGuid(),
                   mods);
    }

    /* ─────────── FUNC ──────────────────────────────────────────── */
    // Contract: the caller consumed modifiers + "func"; i points at the function name.
    private Func ParseFunc(SyntaxToken[] t, ref int i, TypeModifiers mods)
    {
        var nameTok = Consume(t, ref i, EntityNameTypeFunc);
        ParseParamList(t, ref i, out var args);

        UType ret = new UType(PrimitiveType.Void);
        if (LookAhead(t, i, PunctuationArrow, "->"))
        {
            Consume(t, ref i, PunctuationArrow, "->");
            ConsumeType(t, ref i, out ret);       // return type
        }

        var body = ParseOptionalBody(t, ref i, out var innerLocals);

        return new Func(
            nameTok.Source,
            ret,
            Guid.NewGuid(),
            [.. args],
            locals: innerLocals,
            modifiers: mods,
            definitionSentence: body);
    }

    /* ─────────── ACTION ───────────────────────────────────────── */
    // Contract: the caller consumed modifiers + "action"; i points at the action name.
    private Action ParseAction(SyntaxToken[] t, ref int i, TypeModifiers mods)
    {
        var nameTok = Consume(t, ref i, EntityNameTypeAction);
        ParseParamList(t, ref i, out var args);

        var body = ParseOptionalBody(t, ref i, out var innerLocals);
        return new Action(
            nameTok.Source,
            Guid.NewGuid(),
            [.. args],
            locals: innerLocals,
            modifiers: mods,
            definitionSentence: body);
    }
    /*──────────────────────  ParseClass  ──────────────────────*/
    // Contract: the caller consumed modifiers + "class"; i points at the class name.
    private Class ParseClass(SyntaxToken[] t, ref int i, TypeModifiers mods)
    {
        var nameTok = Consume(t, ref i, EntityNameTypeClass);
        Guid declarationId = DeclarationId(nameTok.Source, "class");
        string path = SemanticIdentity.Key(_types.Peek().Path, "class", nameTok.Source);

        /* 2.  body “{ … }”                                                        */
        Consume(t, ref i, MetaBlock, "{");
        using var typeScope = EnterTypeScope(t, i, path);

        var fields = new List<Field>();
        var props = new List<Property>();
        var funcs = new List<Func>();
        var actions = new List<Action>();
        var ifaces = new List<Interface>();
        var classes = new List<Class>();
        var structs = new List<Struct>();
        var records = new List<Record>();
        var enums = new List<Enum>();

        /* optional leading local / global contexts */
        LocalContext? localCtx = null;
        GlobalContext? globalCtx = null;

        while (!LookAhead(t, i, MetaBlock, "}"))
        {
            if (i >= t.Length) throw new FormatException("Class body is missing its closing brace.");
            if (TryReadContext(t, ref i, ref localCtx, ref globalCtx)) continue;
            if (TryConsumeDeclarationPrefix(t, ref i, "field", out var fieldMods))
            { fields.Add(ParseField(t, ref i, fieldMods)); continue; }

            if (TryConsumeDeclarationPrefix(t, ref i, "func", out var funcMods))
            { funcs.Add(ParseFunc(t, ref i, funcMods)); continue; }

            if (TryConsumeDeclarationPrefix(t, ref i, "action", out var actionMods))
            { actions.Add(ParseAction(t, ref i, actionMods)); continue; }

            if (TryConsumeDeclarationPrefix(t, ref i, "class", out var classMods))
            { classes.Add(ParseClass(t, ref i, classMods)); continue; }

            if (TryConsumeDeclarationPrefix(t, ref i, "struct", out var structMods))
            { structs.Add(ParseStruct(t, ref i, structMods)); continue; }

            if (TryConsumeDeclarationPrefix(t, ref i, "record", out var recordMods, allowTypePrefix: true))
            { records.Add(ParseRecord(t, ref i, recordMods)); continue; }

            if (TryConsumeDeclarationPrefix(t, ref i, "interface", out var interfaceMods))
            { ifaces.Add(ParseInterface(t, ref i, interfaceMods)); continue; }

            if (TryConsumeDeclarationPrefix(t, ref i, "enum", out var enumMods))
            { enums.Add(ParseEnum(t, ref i, enumMods)); continue; }

            if (TryBeginTypedDeclaration(t, ref i, out var propertyMods))
            { props.Add(ParseProperty(t, ref i, propertyMods)); continue; }

            i++;   // comment / whitespace / unknown → skip
        }

        Consume(t, ref i, MetaBlock, "}");          // closing brace

        /* 3.  build & return                                                      */
        return new Class(
            nameTok.Source,
            [.. fields], [.. props], [.. funcs], [.. actions],
            [.. ifaces], [.. classes], [.. structs], [.. records], [.. enums],
            declarationId,
            locals: localCtx,
            globals: globalCtx,
            modifiers: mods);
    }
    /*──────────────────────  ParseEnum  ──────────────────────*/
    // Contract: the caller consumed modifiers + "enum"; i points at the enum name.
    private Enum ParseEnum(SyntaxToken[] t, ref int i, TypeModifiers mods)
    {
        var nameTok = Consume(t, ref i, EntityNameTypeEnum);

        /* 2. optional underlying primitive  ( :: t_uint16 ) */
        PrimitiveType underlying = PrimitiveType.Byte;              // language default
        if (LookAhead(t, i, PunctuationScope, "::"))
        {
            Consume(t, ref i, PunctuationScope, "::");
            ConsumeType(t, ref i, out var ut);                       // t_int32 / [t_int32]?
            if (ut.DesignationDepth != 0)
                throw new FormatException("Enum underlying type cannot be a designation.");
            underlying = ut.Type;                                    // only primitive part
        }

        /* 3. body “{ … }”  – members ( NAME [= constant] ) */
        Consume(t, ref i, MetaBlock, "{");

        var members = new List<(string Name, long Value)>();
        long autoVal = 0;

        while (!LookAhead(t, i, MetaBlock, "}"))
        {
            /* identifier token – grammar labels each as entity.name… */
            var idTok = Consume(t, ref i,
                                s => s.StartsWith("entity.name."));

            long value;
            if (LookAhead(t, i, OperatorAssign, "="))
            {
                Consume(t, ref i, OperatorAssign, "=");
                SkipTrivia(t, ref i);
                if (i >= t.Length)
                    throw new FormatException($"Enum member '{idTok.Source}' is missing its assigned value.");
                string literal = t[i++].Source;
                if (literal is "+" or "-")
                {
                    SkipTrivia(t, ref i);
                    if (i >= t.Length) throw new FormatException("Missing signed enum literal.");
                    literal += t[i++].Source;
                }
                if (!Ubytec.Language.Operations.ScalarLiterals.IsInteger(literal))
                    throw new FormatException($"Invalid enum integer '{literal}'.");
                value = Ubytec.Language.Operations.ScalarLiterals.Cell(literal);
                autoVal    = value + 1;             // next implicit value
            }
            else
            {
                value = autoVal++;
            }

            members.Add((idTok.Source, value));

            /* optional trailing comma */
            if (LookAhead(t, i, PunctuationComma, ","))
                Consume(t, ref i, PunctuationComma, ",");

            SkipTrivia(t, ref i);
        }

        Consume(t, ref i, MetaBlock, "}");        // closing brace

        /* 4. determine bit-field property */
        bool isBitfield = members.All(m =>
            m.Value == 0 || (m.Value & (m.Value - 1)) == 0);

        /* 5. build Enum HL-entity */
        return new Enum(
            nameTok.Source,
            [.. members],
            DeclarationId(nameTok.Source, "enum"),
            typeSize: underlying,
            isBitField: isBitfield,
            modifiers: mods);
    }
    /*──────────────────────  ParseStruct  ──────────────────────*/
    // Contract: the caller consumed modifiers + "struct"; i points at the struct name.
    private Struct ParseStruct(SyntaxToken[] t, ref int i, TypeModifiers mods)
    {
        var nameTok = Consume(t, ref i, EntityNameTypeStruct);

        /* 2.  opening brace */
        Consume(t, ref i, MetaBlock, "{");

        /* 3.  member containers */
        var fields = new List<Field>();
        var props = new List<Property>();
        var funcs = new List<Func>();
        var actions = new List<Action>();

        LocalContext? locals = null;
        GlobalContext? globals = null;

        while (!LookAhead(t, i, MetaBlock, "}"))
        {
            if (i >= t.Length) throw new FormatException("Struct body is missing its closing brace.");
            if (TryReadContext(t, ref i, ref locals, ref globals)) continue;
            if (TryConsumeDeclarationPrefix(t, ref i, "field", out var fieldMods))
            { fields.Add(ParseField(t, ref i, fieldMods)); continue; }

            if (TryConsumeDeclarationPrefix(t, ref i, "func", out var funcMods))
            { funcs.Add(ParseFunc(t, ref i, funcMods)); continue; }

            if (TryConsumeDeclarationPrefix(t, ref i, "action", out var actionMods))
            { actions.Add(ParseAction(t, ref i, actionMods)); continue; }

            if (TryBeginTypedDeclaration(t, ref i, out var propertyMods))
            { props.Add(ParseProperty(t, ref i, propertyMods)); continue; }

            /* comments / whitespace / unknown → skip */
            i++;
        }

        Consume(t, ref i, MetaBlock, "}");  // closing brace

        /* 5.  build HL-Struct entity */
        return new Struct(
            nameTok.Source,
            [.. fields], [.. props], [.. funcs], [.. actions],
            DeclarationId(nameTok.Source, "struct"),
            locals,
            globals,
            mods);
    }
    /*──────────────────────  ParseInterface  ──────────────────────*/
    // Contract: the caller consumed modifiers + "interface"; i points at the interface name.
    private Interface ParseInterface(SyntaxToken[] t, ref int i, TypeModifiers mods)
    {
        var nameTok = Consume(t, ref i, EntityNameTypeInterface);

        /* 2.  body “{ … }”                                                           */
        Consume(t, ref i, MetaBlock, "{");

        var props = new List<Property>();
        var methods = new List<Func>();       // funcs without body
        var actions = new List<Action>();     // actions without body

        while (!LookAhead(t, i, MetaBlock, "}"))
        {
            if (i >= t.Length) throw new FormatException("Interface body is missing its closing brace.");
            /* ── function signature: must NOT have a body ───────────────────────── */
            if (TryConsumeDeclarationPrefix(t, ref i, "func", out var funcMods))
            {
                var f = ParseFunc(t, ref i, funcMods);
                if (f.Definition is not null)
                    _errors.Add(new ParseError(
                        t[Math.Min(i, t.Length - 1)].Line, "interface",
                        $"Interface function '{f.Name}' cannot have a body."));
                methods.Add(f);
                continue;
            }

            /* ── action signature: same rule ────────────────────────────────────── */
            if (TryConsumeDeclarationPrefix(t, ref i, "action", out var actionMods))
            {
                var a = ParseAction(t, ref i, actionMods);
                if (a.Definition is not null)
                    _errors.Add(new ParseError(
                        t[Math.Min(i, t.Length - 1)].Line, "interface",
                        $"Interface action '{a.Name}' cannot have a body."));
                actions.Add(a);
                continue;
            }

            /* ── a property signature (explicit-type) ───────────────────────────── */
            if (TryBeginTypedDeclaration(t, ref i, out var propertyMods))
            {
                props.Add(ParseProperty(t, ref i, propertyMods));
                continue;
            }

            /* interface must NOT contain fields or nested type definitions          */
            if (LookAhead(t, i, KeywordControl, "field"))
                _errors.Add(new ParseError(
                    t[i].Line, "interface",
                    "Interfaces cannot declare fields. Use properties instead."));

            if (LookAhead(t, i, KeywordControl, "class") || LookAhead(t, i, KeywordControl, "struct") ||
                LookAhead(t, i, KeywordControl, "record") || LookAhead(t, i, KeywordControl, "interface") ||
                LookAhead(t, i, KeywordControl, "enum"))
                _errors.Add(new ParseError(
                    t[i].Line, "interface",
                    "Interfaces cannot contain nested type declarations."));

            /* skip comments / whitespace / unknown tokens                           */
            i++;
        }

        Consume(t, ref i, MetaBlock, "}");  // closing brace

        /* 3.  build HL-Interface entity                                              */
        return new Interface(
            nameTok.Source,
            [.. props], [.. methods], [.. actions],
            DeclarationId(nameTok.Source, "interface"),
            modifiers: mods);
    }
    /*──────────────────────  ParseRecord  ──────────────────────*/
    // Contract: the caller consumed modifiers + optional "type" + "record"; i points at the record name.
    private Record ParseRecord(SyntaxToken[] t, ref int i, TypeModifiers mods)
    {
        var nameTok = Consume(t, ref i, EntityNameTypeRecord);

        /* 3.  optional positional list “( t_int32 X , … )”  → auto-properties */
        var positionalProps = new List<Property>();
        if (LookAhead(t, i, MetaGrouping, "("))
        {
            Consume(t, ref i, MetaGrouping, "(");
            while (!LookAhead(t, i, MetaGrouping, ")"))
            {
                var positionalMods = ParseModifierFlags(t, ref i);
                var (ut, idTok) = ReadTypedName(t, ref i, s => s == EntityNameArgument || s == EntityNameVarExplicit);

                positionalProps.Add(
                    new Property(idTok.Source, ut,
                                 new AccessorContext([], Guid.NewGuid(), ut),
                                 Guid.NewGuid(), positionalMods));

                if (LookAhead(t, i, PunctuationComma, ",")) Consume(t, ref i, PunctuationComma, ",");
            }
            Consume(t, ref i, MetaGrouping, ")");
        }

        /* 4.  check for a body “{ … }”  — optional */
        Property[] extraProps = [];
        Func[] funcs = [];
        Action[] acts = [];
        LocalContext? localCtx = null;
        GlobalContext? globalCtx = null;

        if (LookAhead(t, i, MetaBlock, "{"))
        {
            Consume(t, ref i, MetaBlock, "{");

            var propsList = new List<Property>();
            var funcsList = new List<Func>();
            var actsList = new List<Action>();

            while (!LookAhead(t, i, MetaBlock, "}"))
            {
                if (i >= t.Length) throw new FormatException("Record body is missing its closing brace.");
                if (TryReadContext(t, ref i, ref localCtx, ref globalCtx)) continue;
                if (TryConsumeDeclarationPrefix(t, ref i, "func", out var funcMods))
                { funcsList.Add(ParseFunc(t, ref i, funcMods)); continue; }

                if (TryConsumeDeclarationPrefix(t, ref i, "action", out var actionMods))
                { actsList.Add(ParseAction(t, ref i, actionMods)); continue; }

                if (TryConsumeDeclarationPrefix(t, ref i, "field", out var fieldMods))
                {
                    _ = ParseField(t, ref i, fieldMods);
                    _errors.Add(new ParseError(
                        t[Math.Min(i, t.Length - 1)].Line,
                        "record",
                        $"Fields are not permitted inside record '{nameTok.Source}'."));
                    continue;
                }

                if (TryBeginTypedDeclaration(t, ref i, out var propertyMods))
                { propsList.Add(ParseProperty(t, ref i, propertyMods)); continue; }

                i++;   // comment / whitespace
            }
            Consume(t, ref i, MetaBlock, "}");   // closing brace

            extraProps = [.. propsList];
            funcs      = [.. funcsList];
            acts       = [.. actsList];
        }

        /* 5.  compose final property array (positional first) */
        var allProps = positionalProps.Concat(extraProps).ToArray();

        /* 6.  build & return Record */
        return new Record(
            nameTok.Source,
            allProps,
            funcs,
            acts,
            id: DeclarationId(nameTok.Source, "record"),
            locals: localCtx,
            globals: globalCtx,
            modifiers: mods);
    }
    /*──────────────────────────  HELPERS  ─────────────────────────*/

    /// <summary>
    /// A leading context keyword owns either a braced group or one admissible
    /// declaration. Other uses of local/global remain declaration modifiers.
    /// </summary>
    private bool IsLocalCallableDeclaration(SyntaxToken[] t, int i)
    {
        int cursor = i;
        if (TryConsumeDeclarationPrefix(t, ref cursor, "func", out var flags))
            return flags.HasFlag(TypeModifiers.Local);
        cursor = i;
        return TryConsumeDeclarationPrefix(t, ref cursor, "action", out flags) &&
            flags.HasFlag(TypeModifiers.Local);
    }

    private bool IsContextDeclaration(SyntaxToken[] t, int i, string keyword)
    {
        int cursor = i;
        if (keyword == "local" && TryBeginTypedDeclaration(t, ref cursor, out var flags) &&
            flags.HasFlag(TypeModifiers.Local)) return true;
        SkipTrivia(t, ref i);
        if (i >= t.Length || !t[i].Scopes.DataSource.Contains(StorageModifier) ||
            !t[i].Source.Equals(keyword, StringComparison.OrdinalIgnoreCase))
            return false;
        return LookAhead(t, i + 1, MetaBlock, "{");
    }

    /// <summary>
    /// Tries to consume a declaration prefix without mutating the caller cursor on failure.
    /// On success, modifiers and the declaration keyword are consumed and <paramref name="i"/>
    /// points at the first token owned by the declaration-specific parser.
    /// </summary>
    private bool TryConsumeDeclarationPrefix(
        SyntaxToken[] t,
        ref int i,
        string keyword,
        out TypeModifiers modifiers,
        bool allowTypePrefix = false)
    {
        var cursor = i;
        SkipTrivia(t, ref cursor);
        modifiers = ParseModifierFlags(t, ref cursor);
        SkipTrivia(t, ref cursor);

        if (allowTypePrefix && LookAhead(t, cursor, KeywordControl, "type"))
        {
            Consume(t, ref cursor, KeywordControl, "type");
            SkipTrivia(t, ref cursor);
        }

        if (!LookAhead(t, cursor, KeywordControl, keyword))
        {
            modifiers = TypeModifiers.None;
            return false;
        }

        Consume(t, ref cursor, KeywordControl, keyword);
        i = cursor;
        return true;
    }

    /// <summary>
    /// Tries to consume declaration modifiers for a declaration that begins directly with a type.
    /// On success <paramref name="i"/> points at that type.
    /// </summary>
    private bool TryBeginTypedDeclaration(
        SyntaxToken[] t,
        ref int i,
        out TypeModifiers modifiers)
    {
        var cursor = i;
        SkipTrivia(t, ref cursor);
        modifiers = ParseModifierFlags(t, ref cursor);
        SkipTrivia(t, ref cursor);

        if (cursor >= t.Length || !t[cursor].Scopes.Helper.IsStorageType)
        {
            modifiers = TypeModifiers.None;
            return false;
        }

        i = cursor;
        return true;
    }

    /* numeric literal → long   (supports  decimal / 0xHEX / 0bBIN) */
    /*──────────────────────  ParseOptionalBody  ──────────────────────*/
    private SyntaxSentence? ParseOptionalBody(SyntaxToken[] t, ref int i, out LocalContext? extractedLocals)
    {
        extractedLocals = null;

        if (LookAhead(t, i, OperatorInlineReturn, "=>"))
        {
            Consume(t, ref i, OperatorInlineReturn, "=>");
            SkipTrivia(t, ref i);
            if (!LookAhead(t, i, MetaBlock, "{"))
            {
                int line = i < t.Length ? t[i].Line : -1;
                var expressionParts = new List<SyntaxToken>();
                while (i < t.Length && t[i].Line == line && t[i].Source is not (";" or "}"))
                {
                    var token = t[i++];
                    if (string.IsNullOrWhiteSpace(token.Source) ||
                        token.Scopes.DataSource.Any(scope => scope.StartsWith("comment."))) continue;
                    // TextMate can include a statement terminator in a reference token.
                    int separator = token.Source.IndexOf(';');
                    if (separator < 0) { expressionParts.Add(token); continue; }
                    if (!string.IsNullOrWhiteSpace(token.Source[(separator + 1)..]))
                        throw new FormatException("Unexpected text after inline return terminator.");
                    if (separator != 0)
                        expressionParts.Add(new SyntaxToken(token.Source[..separator], token.Line,
                            token.StartColumn, token.StartColumn + separator, [.. token.Scopes.DataSource]));
                    break;
                }
                var expressionTokens = expressionParts.ToArray();
                var expression = Ubytec.Language.Operations.ScalarExpressions.Parse(expressionTokens);
                var (inlineTree, _) = ASTCompiler.CompileSyntax(
                    [new Ubytec.Language.Operations.CoreOperations.RETURN { Expression = expression }], expressionTokens);
                if (i < t.Length && t[i].Source == ";") i++;
                return inlineTree.RootSentence;
            }
        }
        else if (!LookAhead(t, i, MetaBlock, "{")) /* 0. body absent → declaration‑only */
            return null;

        /* 1. “{”                                                            */
        Consume(t, ref i, MetaBlock, "{");
        SkipTrivia(t, ref i);                               // ← NEW

        int bodyStart = i;

        // Callable frames accept the same local context syntax, with no global
        // storage context. All leading declarations form one logical context.
        GlobalContext? unusedGlobal = null;
        while (TryReadContext(t, ref i, ref extractedLocals, ref unusedGlobal, allowGlobal: false))
            SkipTrivia(t, ref i);
        bodyStart = i;

        /* 2. seek the matching ‘}’ of the outer body                         */
        int depth = 1;
        while (i < t.Length && depth > 0)
        {
            if (t[i].Source == "{") depth++;
            else if (t[i].Source == "}") depth--;
            i++;
        }

        if (depth != 0) throw new FormatException("Function body has no closing brace.");
        var bodyTokens = t[bodyStart..(i - 1)];

        /* 3. statement layer → SyntaxSentence                               */
        var opCodes = ASTCompiler.Parse(bodyTokens, ResolveType);
        var (tree, compileErrors) = ASTCompiler.CompileSyntax(opCodes, bodyTokens);
        if (compileErrors.Count > 0)
            _errors.Add(new ParseError(compileErrors[0].Row, "body", $"Body contains {compileErrors.Count} statement-level error(s)."));
        foreach (var error in compileErrors)
            _errors.Add(new ParseError(error.Row, error.OpCode.OpCode.ToString(format: "x4"), error.Message));

        return tree.RootSentence;
    }

    /*──────────────────────────  TOKEN UTILS  ─────────────────────*/
    private void SkipTrivia(SyntaxToken[] t, ref int i)
    {
        while (i < t.Length &&
               (string.IsNullOrWhiteSpace(t[i].Source) ||
                t[i].Scopes.Length == 0 ||
                (t[i].Scopes.Length == 1 && t[i].Scopes.Helper.IsSource) ||
                t[i].Scopes.Helper.IsCommentLineDoubleSlash ||
                t[i].Scopes.Helper.IsCommentBlock))
            i++;
    }

    private SyntaxToken ConsumeType(SyntaxToken[] t, ref int i, out UType ut)
    {
        var tk = Consume(t, ref i, s => s.StartsWith(StorageTypePrefix), src: null);
        ut = ParseUType(tk);
        return tk;
    }

    private SyntaxToken Consume(SyntaxToken[] t, ref int i, string scope, string? src = null)
        => Consume(t, ref i, s => s == scope, src);

    private SyntaxToken Consume(SyntaxToken[] t, ref int i, Func<string, bool> scopePred, string? src = null)
    {
        var cursor = i;
        SkipTrivia(t, ref cursor);

        if (cursor >= t.Length)
            throw new FormatException($"Unexpected end of tokens while reading {src ?? "<token>"}.");

        var tk = t[cursor];
        if (!tk.Scopes.DataSource.Any(scopePred) || (src != null && tk.Source != src))
            throw new FormatException($"Expected {src ?? "<token>"} but found '{tk.Source}' at line {tk.Line + 1}.");

        i = cursor + 1;
        return tk;
    }

    /// <summary>
    /// Looks ahead in the token stream starting from index i,
    /// skipping over any trivia tokens (e.g., whitespace, comments),
    /// and checks if the next significant token matches a specific scope and source text.
    /// </summary>
    /// <param name="t">Array of tokens to search.</param>
    /// <param name="i">Current index to start looking ahead from.</param>
    /// <param name="scope">Scope string to match in the lookahead token.</param>
    /// <param name="src">Source text to match exactly in the lookahead token.</param>
    /// <returns>
    /// True if a non-trivia token is found after i that matches both the scope and the exact source text;
    /// otherwise, false.
    /// </returns>
    private bool LookAhead(SyntaxToken[] t, int i, string scope, string src)
    {
        var j = i; // Start from the given index

        // Advance j forward skipping any trivia (whitespace/comments/etc.)
        SkipTrivia(t, ref j);

        // Return true if we didn't run off the end of the array,
        // and the next non-trivia token matches both the specified scope and source text exactly.
        return j < t.Length &&
               t[j].Scopes.DataSource.Contains(scope) &&
               t[j].Source == src;
    }

    private Dictionary<string, string> ParseHeaderArguments(SyntaxToken[] t, ref int i)
    {
        var dict = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        Consume(t, ref i, MetaGrouping, "(");
        while (!LookAhead(t, i, MetaGrouping, ")"))
        {
            SkipTrivia(t, ref i);
            var key = Consume(t, ref i, EntityNameArgument).Source;
            Consume(t, ref i, PunctuationSeparatorKeyValue, ":");
            SkipTrivia(t, ref i);
            var val = t[i++].Source.Trim('"');
            dict[key]=val;
            if (LookAhead(t, i, PunctuationComma, ",")) Consume(t, ref i, PunctuationComma, ",");
        }
        Consume(t, ref i, MetaGrouping, ")");
        return dict;
    }

    private SyntaxToken[] ParseParamList(SyntaxToken[] t, ref int i, out List<Argument> argObjs)
    {
        argObjs = [];
        if (!LookAhead(t, i, MetaGrouping, "(")) return [];

        var start = i;
        Consume(t, ref i, MetaGrouping, "(");
        while (!LookAhead(t, i, MetaGrouping, ")"))
        {
            var mods = ParseModifierFlags(t, ref i);
            var (ut, nameTok) = ReadTypedName(t, ref i, s => s == EntityNameArgument || s == EntityNameVarExplicit);
            argObjs.Add(new Argument(nameTok.Source, ut, Guid.NewGuid(), mods));
            if (LookAhead(t, i, PunctuationComma, ",")) Consume(t, ref i, PunctuationComma, ",");
        }
        Consume(t, ref i, MetaGrouping, ")");
        return t[start..i];
    }

    private UType ParseUType(SyntaxToken tk) => SourceTypeSyntax.Resolve(tk, nominalResolver: ResolveType);

    /// <summary>
    /// Reads every consecutive <c>storage.modifier.ubytec</c> token that starts at
    /// <paramref name="i"/> and converts them to flags.
    /// </summary>
    private TypeModifiers ParseModifierFlags(SyntaxToken[] t, ref int i)
    {
        TypeModifiers mods = TypeModifiers.None;

        while (true)
        {
            SkipTrivia(t, ref i);
            if (i >= t.Length || !t[i].Scopes.Helper.IsModifier)
                break;

            mods |= SourceTypeSyntax.ReadModifier(t[i]);
            i++; // consume the modifier token
        }
        return mods;
    }
}
}

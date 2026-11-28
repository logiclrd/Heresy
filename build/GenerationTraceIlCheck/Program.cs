using System.Globalization;
using System.Reflection;
using System.Reflection.Emit;
using System.Text;
using Heresy.Core.Objects;
using Heresy.Core.Patterns;
using Heresy.Scripting.Compilation;

// Intentionally uses only the pre-trace compiler API so the identical probe
// can run in both checkouts with the same SDK and optimization settings.
if (args.Length != 1) throw new ArgumentException("Specify the output path.");
var samples = new (string Name, string Source, bool BothOrders)[]
{
    ("direct", "Note(0, 0, _O(17)); Off(4, 0);", true),
    ("loops", """
        for (int i = 0; i < 2; i++)
        {
            if (i == 1) continue;
            Note(i, 0, _O(17), 1 + Random());
        }
        int n = 2;
        while (n < 3) { Off(n++, 0); }
        do { n++; } while (n < 5);
        foreach (int row in Enumerable.Range(6, 2)) Cut(row, 0);
        """, true),
    ("groups", """
        for (int i = 0; i < 2; i++)
        {
            using var group = NewNoteGroup();
            group += NoteVirtual(i * 6, _O(17));
            group += NoteVirtual(i * 6, _O(18));
            group.Off(i * 6 + 2);
        }
        """, true),
    ("virtual", """
        using var note = NoteVirtual(0, _O(17));
        note.Note(1, _O(18));
        note.Off(4);
        """, true),
    ("lambda", """
        Action<int> emit = n => Note(n, 0, _O(17));
        for (int i = 3; i >= 0; i--) emit(i);
        """, false),
    ("bound-delegate", """
        using var group = NewNoteGroup();
        group += NoteVirtual(0, _O(17));
        Action<double, double> off = group.Off;
        off(4, 0);
        """, false),
    ("repeated-method-group", """
        using var group = NewNoteGroup();
        group += NoteVirtual(0, _O(17));
        Action<double, double> off = group.Off;
        Action<double, double> equal = group.Off;
        if (off == equal) off(4, 0);
        """, false),
    ("unbound-method-group", """
        Func<double, Heresy.Core.Objects.ObjectId, double, double, double?, double,
            Heresy.Core.Objects.ObjectId?, VirtualNote> make = NoteVirtual;
        using var note = make(0, _O(17), 1, 1, null, 0, null);
        note.Off(4);
        """, false),
    ("factory-delegate", """
        Func<NoteGroup> make = NewNoteGroup;
        using var group = make();
        group += NoteVirtual(0, _O(17));
        group.Off(4);
        """, false),
};

using var output = new StreamWriter(args[0], false, new UTF8Encoding(false));
foreach (var sample in samples)
foreach (bool relaxed in sample.BothOrders ? new[] { false, true } : new[] { true })
foreach (bool f6 in new[] { false, true })
{
    var definition = new ScriptPatternDefinition((ObjectId)1U, "IL comparison")
    {
        Source = (relaxed ? "#order relaxed\n" : "") + sample.Source,
        RowCount = 16,
        ChannelCount = 2,
    };
    var compiled = ScriptCompiler.CompileIncrementalPattern(definition, f6);
    if (!compiled.Success || compiled.Program is null)
        throw new InvalidOperationException(sample.Name + ": "
            + string.Join("; ", compiled.Diagnostics.Select(d => d.Message)));
    Type root = (Type)compiled.Program.GetType()
        .GetFields(BindingFlags.Instance | BindingFlags.NonPublic)
        .Single(f => f.FieldType == typeof(Type)).GetValue(compiled.Program)!;
    output.WriteLine($"=== {sample.Name} relaxed={relaxed} f6={f6} ===");
    new IlSnapshot(root, output).Write();
}

sealed class IlSnapshot(Type root, TextWriter output)
{
    private const BindingFlags Declared = BindingFlags.DeclaredOnly | BindingFlags.Public
        | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static;

    private static readonly Dictionary<short, OpCode> Opcodes = typeof(OpCodes)
        .GetFields(BindingFlags.Public | BindingFlags.Static)
        .Where(f => f.FieldType == typeof(OpCode)).Select(f => (OpCode)f.GetValue(null)!)
        .GroupBy(op => op.Value).ToDictionary(g => g.Key, g => g.First());

    // Normalize only generated assembly identity and the random root name.
    // Preserve external assembly/type/member identities and all actual operands.
    private string TypeName(Type type)
    {
        if (type.IsGenericParameter)
            return (type.DeclaringMethod is null ? "!" : "!!") + type.GenericParameterPosition;
        if (type.IsByRef) return TypeName(type.GetElementType()!) + "&";
        if (type.IsPointer) return TypeName(type.GetElementType()!) + "*";
        if (type.IsArray) return TypeName(type.GetElementType()!)
            + (type.IsSZArray ? "[]" : "[" + (type.GetArrayRank() == 1 ? "*" : new string(',', type.GetArrayRank() - 1)) + "]");
        if (type.IsGenericType && !type.IsGenericTypeDefinition)
            return TypeName(type.GetGenericTypeDefinition()) + "<"
                + string.Join(",", type.GetGenericArguments().Select(TypeName)) + ">";
        string name = type.FullName ?? type.Name;
        return type.Assembly == root.Assembly
            ? "<generated>:" + name.Replace(root.Name, "<root>", StringComparison.Ordinal)
            : type.Assembly.GetName().Name + ":" + name;
    }

    private string MethodName(MethodBase method)
        => TypeName(method.DeclaringType!) + "::" + method.Name
            + (method.IsGenericMethod ? "<" + string.Join(",", method.GetGenericArguments().Select(TypeName)) + ">" : "")
            + "(" + string.Join(",", method.GetParameters().Select(p => TypeName(p.ParameterType))) + ")"
            + (method is MethodInfo info ? "->" + TypeName(info.ReturnType) : "");

    private string FieldName(FieldInfo field)
        => TypeName(field.DeclaringType!) + "::" + field.Name + ":" + TypeName(field.FieldType);

    private string MemberName(MemberInfo member) => member switch
    {
        Type type => TypeName(type),
        MethodBase method => MethodName(method),
        FieldInfo field => FieldName(field),
        _ => throw new InvalidOperationException("Unsupported IL member: " + member),
    };

    private static IEnumerable<Type> Types(Type type)
    {
        yield return type;
        foreach (Type nested in type.GetNestedTypes(Declared))
        foreach (Type child in Types(nested))
            yield return child;
    }

    public void Write()
    {
        foreach (var type in Types(root).OrderBy(TypeName, StringComparer.Ordinal))
        {
            output.WriteLine($"type {TypeName(type)} {type.Attributes} base={TypeName(type.BaseType!)}");
            foreach (var implemented in type.GetInterfaces().Select(TypeName).OrderBy(n => n, StringComparer.Ordinal))
                output.WriteLine(" interface " + implemented);
            foreach (var field in type.GetFields(Declared).OrderBy(FieldName, StringComparer.Ordinal))
                output.WriteLine($" field {FieldName(field)} {field.Attributes}");

            var methods = type.GetMethods(Declared).Cast<MethodBase>()
                .Concat(type.GetConstructors(Declared));
            if (type.TypeInitializer is { } initializer)
                methods = methods.Append(initializer);
            foreach (var method in methods.Distinct().OrderBy(MethodName, StringComparer.Ordinal))
                WriteMethod(method);
        }
    }

    private void WriteMethod(MethodBase method)
    {
        output.WriteLine($" method {MethodName(method)} {method.Attributes} {method.GetMethodImplementationFlags()} {method.CallingConvention}");
        var body = method.GetMethodBody();
        if (body is null) { output.WriteLine("  no body"); return; }
        output.WriteLine($"  stack={body.MaxStackSize} initlocals={body.InitLocals}");
        foreach (var local in body.LocalVariables)
            output.WriteLine($"  local {local.LocalIndex} {TypeName(local.LocalType)} pinned={local.IsPinned}");
        foreach (var clause in body.ExceptionHandlingClauses)
            output.WriteLine($"  eh {clause.Flags} {clause.TryOffset}:{clause.TryLength} "
                + $"{clause.HandlerOffset}:{clause.HandlerLength} "
                + (clause.Flags == ExceptionHandlingClauseOptions.Clause
                    ? TypeName(clause.CatchType!) : clause.Flags == ExceptionHandlingClauseOptions.Filter
                    ? clause.FilterOffset.ToString(CultureInfo.InvariantCulture) : ""));
        byte[] il = body.GetILAsByteArray() ?? throw new InvalidOperationException("Missing IL");
        Type[] typeArgs = method.DeclaringType!.GetGenericArguments();
        Type[] methodArgs = method.IsGenericMethod ? method.GetGenericArguments() : Type.EmptyTypes;
        for (int i = 0; i < il.Length;)
        {
            int offset = i;
            short key = il[i++];
            if (key == 0xfe) key = unchecked((short)(0xfe00 | il[i++]));
            OpCode op = Opcodes[key];
            string operand;
            if (op.OperandType is OperandType.InlineField or OperandType.InlineMethod
                or OperandType.InlineType or OperandType.InlineTok)
            {
                int token = BitConverter.ToInt32(il, i);
                operand = MemberName(method.Module.ResolveMember(token, typeArgs, methodArgs)
                    ?? throw new InvalidOperationException("Unresolved IL member"));
                i += 4;
            }
            else if (op.OperandType == OperandType.InlineString)
            {
                operand = System.Text.Json.JsonSerializer.Serialize(method.Module.ResolveString(BitConverter.ToInt32(il, i)));
                i += 4;
            }
            else
            {
                // Branch offsets, switches, variable indices, and numeric constants
                // remain exact. Fail closed on an unhandled metadata operand.
                int size = op.OperandType switch
                {
                    OperandType.InlineNone => 0,
                    OperandType.ShortInlineBrTarget or OperandType.ShortInlineI or OperandType.ShortInlineVar => 1,
                    OperandType.InlineVar => 2,
                    OperandType.InlineBrTarget or OperandType.InlineI or OperandType.ShortInlineR => 4,
                    OperandType.InlineI8 or OperandType.InlineR => 8,
                    OperandType.InlineSwitch => checked(4 + 4 * BitConverter.ToInt32(il, i)),
                    _ => throw new InvalidOperationException("Unsupported IL operand: " + op.OperandType),
                };
                operand = Convert.ToHexString(il.AsSpan(i, size));
                i += size;
            }
            output.WriteLine($"  {offset:X4} {op.Name} {operand}");
        }
    }
}

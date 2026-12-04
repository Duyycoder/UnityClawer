using System.Text.RegularExpressions;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace UnityClawer.RecoveryScore;

/// <summary>What one method does, in terms that survive compilation: calls, objects made, text.</summary>
public sealed class MethodFacts
{
    public HashSet<string> Facts { get; } = new(StringComparer.Ordinal);
    public bool HasBody { get; set; }
}

public sealed class TypeFacts
{
    public HashSet<string> Members { get; } = new(StringComparer.Ordinal);
    public Dictionary<string, MethodFacts> Methods { get; } = new(StringComparer.Ordinal);
    public Dictionary<string, int> Tokens { get; } = new(StringComparer.Ordinal);
}

/// <summary>Types by full name, read from a folder of C# without needing it to compile.</summary>
public sealed partial class CodeIndex
{
    private static readonly CSharpParseOptions Options = new(
        LanguageVersion.Latest,
        preprocessorSymbols: ["UNITY_ANDROID", "UNITY_2022_1_OR_NEWER", "UNITY_6000_0_OR_NEWER", "ENABLE_IL2CPP"]);

    public Dictionary<string, TypeFacts> Types { get; } = new(StringComparer.Ordinal);

    /// <summary>What each file declares itself, so a partial class is not counted once per part.</summary>
    public Dictionary<string, Dictionary<string, TypeFacts>> Files { get; } = new(StringComparer.OrdinalIgnoreCase);

    // Compiler-generated names (<Foo>b__0, <>c__DisplayClass1_0) are not legal C#, so they are
    // respelled before parsing as cg_Foo_cg_b__0.
    [GeneratedRegex(@"<(?<name>[\w.]*)>(?=[a-z0-9]+__|c\b)")]
    private static partial Regex GeneratedName();

    [GeneratedRegex(@"^cg_(?<name>\w+?)_cg_")]
    private static partial Regex OwnerName();

    [GeneratedRegex(@"\{[^{}]*\}")]
    private static partial Regex Placeholder();

    public static CodeIndex Load(string root, Func<string, bool> include)
    {
        CodeIndex index = new();
        foreach (string file in Directory.EnumerateFiles(root, "*.cs", SearchOption.AllDirectories).Where(include))
        {
            string text = GeneratedName().Replace(File.ReadAllText(file), "cg_${name}_cg_");
            SyntaxNode tree = CSharpSyntaxTree.ParseText(text, Options).GetRoot();
            Dictionary<string, TypeFacts> declared = new(StringComparer.Ordinal);
            foreach (BaseTypeDeclarationSyntax type in tree.DescendantNodes(n => n is not BaseTypeDeclarationSyntax)
                .OfType<BaseTypeDeclarationSyntax>())
            {
                string name = FullName(type);
                Add(declared, type, name);
                Add(index.Types, type, name);
            }

            if (declared.Count > 0)
            {
                index.Files[file] = declared;
            }
        }

        return index;
    }

    private static string FullName(BaseTypeDeclarationSyntax type) => string.Join('.', type.Ancestors()
        .OfType<BaseNamespaceDeclarationSyntax>().Reverse().Select(n => n.Name.ToString())
        .Append(type.Identifier.Text));

    private static void Add(Dictionary<string, TypeFacts> types, BaseTypeDeclarationSyntax type, string name)
    {
        // Partial classes accumulate; nested types count towards the type that contains them.
        if (!types.TryGetValue(name, out TypeFacts? facts))
        {
            types[name] = facts = new TypeFacts();
        }

        foreach (SyntaxNode node in type.DescendantNodes())
        {
            switch (node)
            {
                case MethodDeclarationSyntax method:
                    AddMethod(facts, method, method.Identifier.Text, (SyntaxNode?)method.Body ?? method.ExpressionBody);
                    break;
                case ConstructorDeclarationSyntax constructor when constructor.Parent == type:
                    AddMethod(facts, constructor, ".ctor", (SyntaxNode?)constructor.Body ?? constructor.ExpressionBody);
                    break;
                case PropertyDeclarationSyntax property when !IsGenerated(property):
                    facts.Members.Add(property.Identifier.Text);
                    break;
                case FieldDeclarationSyntax field when !IsGenerated(field):
                    facts.Members.UnionWith(field.Declaration.Variables.Select(v => v.Identifier.Text)
                        .Where(v => !v.StartsWith("cg_", StringComparison.Ordinal)));
                    break;
                case EnumMemberDeclarationSyntax member:
                    facts.Members.Add(member.Identifier.Text);
                    break;
            }
        }

        AddTokens(facts, type);
    }

    private static bool IsGenerated(SyntaxNode node) => node.Ancestors().OfType<TypeDeclarationSyntax>()
        .Any(t => t.Identifier.Text.StartsWith("cg_", StringComparison.Ordinal));

    /// <summary>Lambdas, local functions and coroutines are credited to the method they were written in.</summary>
    private static void AddMethod(TypeFacts type, SyntaxNode method, string name, SyntaxNode? body)
    {
        string? owner = method.Ancestors().OfType<TypeDeclarationSyntax>().Select(t => t.Identifier.Text)
            .Prepend(name).Select(n => OwnerName().Match(n)).FirstOrDefault(m => m.Success)?.Groups["name"].Value;
        if (owner is null && IsGenerated(method))
        {
            return;
        }

        name = owner ?? name;
        type.Members.Add(name);
        if (!type.Methods.TryGetValue(name, out MethodFacts? facts))
        {
            type.Methods[name] = facts = new MethodFacts();
        }

        if (body is null || IsStub(body))
        {
            return;
        }

        facts.HasBody = true;
        foreach (SyntaxNode node in body.DescendantNodes())
        {
            string? fact = node switch
            {
                InvocationExpressionSyntax call => CallName(call.Expression),
                ObjectCreationExpressionSyntax made => Created(SimpleName(made.Type)),
                LiteralExpressionSyntax text when text.IsKind(SyntaxKind.StringLiteralExpression) => Text(text.Token.ValueText),
                InterpolatedStringExpressionSyntax text => Text(string.Concat(text.Contents.Select(
                    c => c is InterpolatedStringTextSyntax part ? part.TextToken.ValueText : "{}"))),
                _ => null,
            };
            if (fact is not null)
            {
                facts.Facts.Add(fact);
            }
        }
    }

    private static bool IsStub(SyntaxNode body) =>
        body is BlockSyntax { Statements: [ThrowStatementSyntax { Expression: LiteralExpressionSyntax }] };

    /// <summary>The object made, or null for closures and the null checks the compiler adds.</summary>
    private static string? Created(string type) =>
        type == "NullReferenceException" || type.StartsWith("cg_", StringComparison.Ordinal) ? null : "new " + type;

    private static string? Text(string value) =>
        string.IsNullOrWhiteSpace(value) ? null : "\"" + Placeholder().Replace(value, "{}");

    /// <summary>The method called, or null for what the compiler adds, inlines or rewrites.</summary>
    private static string? CallName(ExpressionSyntax target)
    {
        string name = SimpleName(target);
        return name.Length == 0
            || name is "nameof" or "Format" or "Concat" or "TypeInfo" or "MethodInfo"
            || name.StartsWith("get_", StringComparison.Ordinal) || name.StartsWith("set_", StringComparison.Ordinal)
            || name.StartsWith("add_", StringComparison.Ordinal) || name.StartsWith("remove_", StringComparison.Ordinal)
            || name.StartsWith("op_", StringComparison.Ordinal) || name.StartsWith("FUN_", StringComparison.Ordinal)
            || name.Contains("il2cpp", StringComparison.OrdinalIgnoreCase)
            ? null
            : name;
    }

    private static string SimpleName(SyntaxNode node) => node switch
    {
        SimpleNameSyntax name => name.Identifier.Text,
        QualifiedNameSyntax name => name.Right.Identifier.Text,
        MemberAccessExpressionSyntax access => access.Name.Identifier.Text,
        MemberBindingExpressionSyntax binding => binding.Name.Identifier.Text,
        _ => string.Empty,
    };

    /// <summary>Counts runs of three tokens, with local variables unnamed because compilation drops them.</summary>
    private static void AddTokens(TypeFacts facts, BaseTypeDeclarationSyntax type)
    {
        HashSet<string> locals = type.DescendantNodes().OfType<LocalDeclarationStatementSyntax>()
            .SelectMany(l => l.Declaration.Variables).Select(v => v.Identifier.Text).ToHashSet(StringComparer.Ordinal);
        string[] tokens = type.DescendantTokens(n => n is not AttributeListSyntax)
            .Select(t => locals.Contains(t.Text) ? "local" : t.Text).ToArray();
        for (int i = 0; i + 2 < tokens.Length; i++)
        {
            string run = $"{tokens[i]} {tokens[i + 1]} {tokens[i + 2]}";
            facts.Tokens[run] = facts.Tokens.GetValueOrDefault(run) + 1;
        }
    }
}

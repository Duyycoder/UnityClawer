using System.Globalization;
using UnityClawer.Core.Projects;
using UnityClawer.RecoveryScore;

// Scores recovered C# against the source it was built from. The source is only ever an answer
// key: nothing here feeds back into recovery.
if (args.Length is < 2 or > 3)
{
    Console.Error.WriteLine("Usage: RecoveryScore <source dir> <recovered dir> [per-file.csv]");
    return 64;
}

CodeIndex source = CodeIndex.Load(args[0], f => !f.Replace('\\', '/').Contains("/Editor/", StringComparison.OrdinalIgnoreCase));
CodeIndex recovered = CodeIndex.Load(args[1], _ => true);

// Recovery leaves bundled SDKs out, so they are left out of the score by the same rule.
foreach ((string file, Dictionary<string, TypeFacts> types) in source.Files.ToList())
{
    if (types.Keys.All(t => CodeOwnership.ClassifyNamespace(t.Contains('.') ? t[..t.LastIndexOf('.')] : null) != CodeOwner.Game))
    {
        source.Files.Remove(file);
    }
}

int filesFound = 0, members = 0, membersFound = 0, methods = 0, withBody = 0, good = 0;
double similaritySum = 0, scoreSum = 0;
List<string> rows = ["file,types,types found,members,members found,similarity,methods with logic,logic score"];
foreach ((string file, Dictionary<string, TypeFacts> types) in source.Files)
{
    int typesFound = 0, fileMembers = 0, fileMembersFound = 0, fileMethods = 0;
    double fileSimilarity = 0, fileScore = 0;
    foreach ((string name, TypeFacts expected) in types)
    {
        TypeFacts? actual = recovered.Types.GetValueOrDefault(name);
        typesFound += actual is null ? 0 : 1;
        fileMembers += expected.Members.Count;
        fileMembersFound += actual is null ? 0 : expected.Members.Count(actual.Members.Contains);
        fileSimilarity += actual is null ? 0 : Similarity(source.Types[name].Tokens, actual.Tokens);

        // Methods that call nothing and hold no text leave nothing to check, so they are not scored.
        foreach ((string method, MethodFacts facts) in expected.Methods.Where(m => m.Value.Facts.Count > 0))
        {
            fileMethods++;
            MethodFacts? found = actual?.Methods.GetValueOrDefault(method);
            withBody += found?.HasBody == true ? 1 : 0;
            double score = found is null ? 0
                : 2.0 * facts.Facts.Count(found.Facts.Contains) / (facts.Facts.Count + found.Facts.Count);
            fileScore += score;
            good += score >= 0.8 ? 1 : 0;
        }
    }

    filesFound += typesFound == types.Count ? 1 : 0;
    members += fileMembers;
    membersFound += fileMembersFound;
    methods += fileMethods;
    similaritySum += fileSimilarity / types.Count;
    scoreSum += fileScore;
    rows.Add(string.Create(CultureInfo.InvariantCulture,
        $"\"{Path.GetRelativePath(args[0], file)}\",{types.Count},{typesFound},{fileMembers},{fileMembersFound},{fileSimilarity / types.Count:F3},{fileMethods},{(fileMethods == 0 ? 1 : fileScore / fileMethods):F3}"));
}

Console.WriteLine($"Files with every type recovered : {Share(filesFound, source.Files.Count)}");
Console.WriteLine($"Members recovered by name       : {Share(membersFound, members)}");
Console.WriteLine($"Average text similarity per file: {similaritySum / source.Files.Count:P1}");
Console.WriteLine($"Methods with logic, body found  : {Share(withBody, methods)}");
Console.WriteLine($"Average logic score per method  : {scoreSum / methods:P1}");
Console.WriteLine($"Methods scoring 80% or more     : {Share(good, methods)}");
if (args.Length == 3)
{
    File.WriteAllLines(args[2], rows);
}

return 0;

static string Share(int part, int whole) => $"{part:N0} / {whole:N0} ({(double)part / whole:P1})";

static double Similarity(Dictionary<string, int> a, Dictionary<string, int> b)
{
    int total = a.Values.Sum() + b.Values.Sum();
    return total == 0 ? 1 : 2.0 * a.Sum(t => Math.Min(t.Value, b.GetValueOrDefault(t.Key))) / total;
}

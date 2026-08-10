using System.Text;
using System.Text.Json;
using ICSharpCode.Decompiler;
using ICSharpCode.Decompiler.CSharp;
using ICSharpCode.Decompiler.Metadata;
using ICSharpCode.Decompiler.TypeSystem;

namespace UnityClawer.Decompiler;

/// <summary>
/// Per-type C# decompiler worker.
///
/// Rationale: <c>ilspycmd -p</c> decompiles a whole assembly inside a
/// <see cref="System.Threading.Tasks.Parallel"/> loop, so a single method that
/// ILSpy cannot handle throws and aborts the entire assembly. On Cpp2IL output
/// (where imperfect CIL is expected) that loses thousands of recoverable types.
///
/// This worker decompiles one type at a time and isolates failures, so a bad
/// method costs exactly one type instead of the whole assembly. Every type gets
/// an entry in the manifest with its recovery status.
/// </summary>
internal static class Program
{
	private static int Main(string[] args)
	{
		if (args.Length < 2)
		{
			Console.Error.WriteLine("usage: UnityClawer.Decompiler <assembly.dll> <outputDir> [--refs <dir>]... [--manifest <path>] [--language <ver>]");
			return 2;
		}

		string assemblyPath = Path.GetFullPath(args[0]);
		string outputDir = Path.GetFullPath(args[1]);
		List<string> searchDirectories = [];
		string? manifestPath = null;
		string languageVersion = "CSharp7_3";

		for (int i = 2; i < args.Length; i++)
		{
			switch (args[i])
			{
				case "--refs" when i + 1 < args.Length:
					searchDirectories.Add(Path.GetFullPath(args[++i]));
					break;
				case "--manifest" when i + 1 < args.Length:
					manifestPath = Path.GetFullPath(args[++i]);
					break;
				case "--language" when i + 1 < args.Length:
					languageVersion = args[++i];
					break;
			}
		}

		if (!File.Exists(assemblyPath))
		{
			Console.Error.WriteLine($"error: assembly not found: {assemblyPath}");
			return 2;
		}

		// Sibling assemblies are the primary reference source for Cpp2IL output.
		searchDirectories.Insert(0, Path.GetDirectoryName(assemblyPath)!);
		Directory.CreateDirectory(outputDir);

		DecompilerSettings settings = BuildSettings(languageVersion);

		UniversalAssemblyResolver resolver = new(assemblyPath, throwOnError: false, targetFramework: null);
		foreach (string directory in searchDirectories.Distinct(StringComparer.OrdinalIgnoreCase))
		{
			if (Directory.Exists(directory))
			{
				resolver.AddSearchDirectory(directory);
			}
		}

		CSharpDecompiler decompiler;
		try
		{
			decompiler = new CSharpDecompiler(assemblyPath, resolver, settings);
		}
		catch (Exception exception)
		{
			Console.Error.WriteLine($"error: cannot open assembly: {exception.Message}");
			WriteManifest(manifestPath, assemblyPath, 0, 0, 0, [], fatal: exception.Message);
			return 1;
		}

		List<ITypeDefinition> topLevelTypes = [];
		try
		{
			foreach (ITypeDefinition type in decompiler.TypeSystem.MainModule.TypeDefinitions)
			{
				// Nested types are emitted with their declaring type.
				if (type.DeclaringType is null)
				{
					topLevelTypes.Add(type);
				}
			}
		}
		catch (Exception exception)
		{
			Console.Error.WriteLine($"error: cannot enumerate types: {exception.Message}");
			WriteManifest(manifestPath, assemblyPath, 0, 0, 0, [], fatal: exception.Message);
			return 1;
		}

		int recovered = 0;
		int failed = 0;
		List<FailureRecord> failures = [];
		HashSet<string> usedPaths = new(StringComparer.OrdinalIgnoreCase);

		foreach (ITypeDefinition type in topLevelTypes)
		{
			string typeName = type.FullTypeName.ToString();
			try
			{
				string code = decompiler.DecompileTypeAsString(type.FullTypeName);
				string target = ResolveOutputPath(outputDir, type, usedPaths);
				File.WriteAllText(target, code, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
				recovered++;
			}
			catch (Exception exception)
			{
				failed++;
				if (failures.Count < 2000)
				{
					failures.Add(new FailureRecord(typeName, Summarize(exception)));
				}

				// Preserve the shape of the type even when its bodies cannot be
				// decompiled, so the class/field surface is never silently lost.
				TryWriteMetadataStub(outputDir, type, usedPaths, exception);
			}
		}

		Console.WriteLine($"types={topLevelTypes.Count} recovered={recovered} failed={failed}");
		WriteManifest(manifestPath, assemblyPath, topLevelTypes.Count, recovered, failed, failures, fatal: null);

		// Partial success is still success: the caller reads the manifest.
		return recovered > 0 || topLevelTypes.Count == 0 ? 0 : 1;
	}

	private static DecompilerSettings BuildSettings(string languageVersion)
	{
		LanguageVersion parsed = Enum.TryParse(languageVersion, ignoreCase: true, out LanguageVersion value)
			? value
			: LanguageVersion.CSharp7_3;

		DecompilerSettings settings = new(parsed)
		{
			ThrowOnAssemblyResolveErrors = false,
			RemoveDeadCode = false,
			RemoveDeadStores = false,
			AlwaysShowEnumMemberValues = true,
			ShowXmlDocumentation = true,
		};

		return settings;
	}

	private static string ResolveOutputPath(string outputDir, ITypeDefinition type, HashSet<string> usedPaths)
	{
		string directory = outputDir;
		if (!string.IsNullOrEmpty(type.Namespace))
		{
			directory = Path.Combine(outputDir, SanitizeSegment(type.Namespace));
			Directory.CreateDirectory(directory);
		}

		string baseName = SanitizeSegment(type.Name);
		if (baseName.Length == 0)
		{
			baseName = "Type";
		}

		string candidate = Path.Combine(directory, baseName + ".cs");
		int suffix = 1;
		while (!usedPaths.Add(candidate))
		{
			candidate = Path.Combine(directory, $"{baseName}_{suffix++}.cs");
		}

		return candidate;
	}

	private static string SanitizeSegment(string value)
	{
		StringBuilder builder = new(value.Length);
		foreach (char character in value)
		{
			builder.Append(char.IsLetterOrDigit(character) || character is '_' or '.' or '-' ? character : '_');
		}

		// Trailing dots and spaces are not addressable on Windows.
		return builder.ToString().Trim('.', ' ');
	}

	private static void TryWriteMetadataStub(string outputDir, ITypeDefinition type, HashSet<string> usedPaths, Exception exception)
	{
		try
		{
			string directory = Path.Combine(outputDir, "_failed");
			Directory.CreateDirectory(directory);

			string baseName = SanitizeSegment($"{type.Namespace}.{type.Name}".Trim('.'));
			if (baseName.Length == 0)
			{
				baseName = "Type";
			}

			string candidate = Path.Combine(directory, baseName + ".cs");
			int suffix = 1;
			while (!usedPaths.Add(candidate))
			{
				candidate = Path.Combine(directory, $"{baseName}_{suffix++}.cs");
			}

			StringBuilder builder = new();
			builder.AppendLine("// UnityClawer: full decompilation failed for this type.");
			builder.AppendLine($"// Reason: {Summarize(exception)}");
			builder.AppendLine("// The signature surface below comes from IL2CPP metadata and is reliable;");
			builder.AppendLine("// method bodies are unavailable here. Cross-check dump.cs / Ghidra pseudo-C.");
			builder.AppendLine();

			if (!string.IsNullOrEmpty(type.Namespace))
			{
				builder.AppendLine($"namespace {type.Namespace};");
				builder.AppendLine();
			}

			builder.AppendLine($"// {type.Kind}: {type.FullTypeName}");
			foreach (IField field in type.Fields)
			{
				builder.AppendLine($"//   field: {field.ReturnType.Name} {field.Name}");
			}

			foreach (IMethod method in type.Methods)
			{
				string parameters = string.Join(", ", method.Parameters.Select(p => $"{p.Type.Name} {p.Name}"));
				builder.AppendLine($"//   method: {method.ReturnType.Name} {method.Name}({parameters})");
			}

			File.WriteAllText(candidate, builder.ToString(), new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
		}
		catch
		{
			// A stub is best-effort; never let it mask the original failure.
		}
	}

	private static string Summarize(Exception exception)
	{
		string message = exception.Message.ReplaceLineEndings(" ").Trim();
		return message.Length > 300 ? message[..300] : message;
	}

	private static void WriteManifest(
		string? manifestPath,
		string assemblyPath,
		int total,
		int recovered,
		int failed,
		List<FailureRecord> failures,
		string? fatal)
	{
		if (manifestPath is null)
		{
			return;
		}

		try
		{
			Directory.CreateDirectory(Path.GetDirectoryName(manifestPath)!);
			DecompileManifest manifest = new(
				Path.GetFileName(assemblyPath),
				total,
				recovered,
				failed,
				fatal,
				failures);

			File.WriteAllText(
				manifestPath,
				JsonSerializer.Serialize(manifest, new JsonSerializerOptions { WriteIndented = true }));
		}
		catch (Exception exception)
		{
			Console.Error.WriteLine($"warning: cannot write manifest: {exception.Message}");
		}
	}
}

internal sealed record FailureRecord(string Type, string Reason);

internal sealed record DecompileManifest(
	string Assembly,
	int TotalTypes,
	int RecoveredTypes,
	int FailedTypes,
	string? FatalError,
	List<FailureRecord> Failures);

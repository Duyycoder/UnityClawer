using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;

namespace UnityClawer.Gui;

/// <summary>
/// Local control panel for UnityClawer. It drives the existing CLI as a child
/// process (so a decompiler crash can never take the UI down) and adds the two
/// things a command line cannot give you: a live log, and a coverage view that
/// compares recovered code against the original Unity project.
/// </summary>
internal static class Program
{
	private static readonly RunState State = new();

	private static void Main(string[] args)
	{
		string workspaceRoot = ResolveWorkspaceRoot(args);

		WebApplicationBuilder builder = WebApplication.CreateBuilder(args);
		builder.Logging.ClearProviders();
		builder.WebHost.UseUrls("http://127.0.0.1:5099");

		WebApplication app = builder.Build();

		app.MapGet("/", () => Results.Content(UiPage.Html, "text/html; charset=utf-8"));

		app.MapGet("/api/context", () =>
		{
			List<string> candidates = [];
			List<string> projects = [];
			try
			{
				foreach (string file in Directory.EnumerateFiles(workspaceRoot, "*.*", SearchOption.TopDirectoryOnly))
				{
					string extension = Path.GetExtension(file).ToLowerInvariant();
					if (extension is ".apk" or ".aab" or ".apks" or ".xapk")
					{
						candidates.Add(file);
					}
				}

				foreach (string directory in Directory.EnumerateDirectories(workspaceRoot))
				{
					if (File.Exists(Path.Combine(directory, "ProjectSettings", "ProjectVersion.txt")))
					{
						projects.Add(directory);
					}
				}
			}
			catch (IOException)
			{
				// A partially readable workspace should still render the page.
			}

			return Results.Json(new
			{
				workspaceRoot,
				candidates,
				projects,
				defaultOutput = Path.Combine(workspaceRoot, "output"),
				defaultTools = File.Exists(Path.Combine(workspaceRoot, "tools.local.json"))
					? Path.Combine(workspaceRoot, "tools.local.json")
					: string.Empty,
			});
		});

		app.MapPost("/api/run", async (RunRequest request) =>
		{
			if (State.IsRunning)
			{
				return Results.Conflict(new { error = "A run is already in progress." });
			}

			if (string.IsNullOrWhiteSpace(request.Input) || !Path.Exists(request.Input))
			{
				return Results.BadRequest(new { error = "Input path does not exist." });
			}

			string output = string.IsNullOrWhiteSpace(request.Output)
				? Path.Combine(workspaceRoot, "output", Path.GetFileNameWithoutExtension(request.Input))
				: request.Output;

			List<string> arguments =
			[
				"analyze", request.Input,
				"-o", output,
				"--profile", string.IsNullOrWhiteSpace(request.Profile) ? "max" : request.Profile,
				"--timeout-minutes", request.TimeoutMinutes > 0 ? request.TimeoutMinutes.ToString() : "60",
			];

			if (!string.IsNullOrWhiteSpace(request.Tools))
			{
				arguments.Add("--tools");
				arguments.Add(request.Tools);
			}

			if (request.Resume)
			{
				arguments.Add("--resume");
			}

			// Off unless asked for: these branches disassemble the bundled SDKs and re-run the
			// DEX decompilers, which cost hours and change nothing in the recovered C#. The
			// pass over libil2cpp is not part of this and runs either way.
			if (request.Deep)
			{
				arguments.Add("--deep");
			}

			if (!string.IsNullOrWhiteSpace(request.GhidraHeap))
			{
				arguments.Add("--ghidra-heap");
				arguments.Add(request.GhidraHeap);
			}

			await State.StartAsync(workspaceRoot, arguments, output);
			return Results.Json(new { started = true, output });
		});

		app.MapGet("/api/status", () => Results.Json(State.Snapshot()));

		app.MapPost("/api/stop", () =>
		{
			State.Stop();
			return Results.Json(new { stopped = true });
		});

		// Coverage: how much of the original project leaked into the APK output.
		app.MapGet("/api/coverage", (string projectDir, string recoveredDir) =>
		{
			if (!Directory.Exists(projectDir) || !Directory.Exists(recoveredDir))
			{
				return Results.BadRequest(new { error = "projectDir or recoveredDir does not exist." });
			}

			HashSet<string> sourceTypes = CollectTypeNames(projectDir, "*.cs", skipEditorFolders: true);
			HashSet<string> recoveredTypes = CollectTypeNames(recoveredDir, "*.cs", skipEditorFolders: false);

			List<string> leaked = sourceTypes.Intersect(recoveredTypes, StringComparer.Ordinal).Order(StringComparer.Ordinal).ToList();
			List<string> notFound = sourceTypes.Except(recoveredTypes, StringComparer.Ordinal).Order(StringComparer.Ordinal).ToList();

			double percentage = sourceTypes.Count == 0 ? 0 : Math.Round(leaked.Count * 100.0 / sourceTypes.Count, 1);

			return Results.Json(new
			{
				sourceTypeCount = sourceTypes.Count,
				recoveredTypeCount = recoveredTypes.Count,
				leakedCount = leaked.Count,
				leakedPercent = percentage,
				leakedSample = leaked.Take(400),
				notFoundSample = notFound.Take(400),
			});
		});

		// Search recovered code, so a specific class can be located immediately.
		app.MapGet("/api/search", (string root, string query, int? limit) =>
		{
			if (!Directory.Exists(root) || string.IsNullOrWhiteSpace(query))
			{
				return Results.BadRequest(new { error = "root must exist and query must be non-empty." });
			}

			int cap = Math.Clamp(limit ?? 200, 1, 2000);
			List<object> hits = [];

			foreach (string file in Directory.EnumerateFiles(root, "*.cs", SearchOption.AllDirectories))
			{
				if (hits.Count >= cap)
				{
					break;
				}

				try
				{
					string text = File.ReadAllText(file);
					int index = text.IndexOf(query, StringComparison.OrdinalIgnoreCase);
					if (index >= 0)
					{
						int line = text.Take(index).Count(c => c == '\n') + 1;
						hits.Add(new { file, line });
					}
				}
				catch (IOException)
				{
					// Skip unreadable files rather than aborting the search.
				}
			}

			return Results.Json(new { count = hits.Count, hits });
		});

		app.MapGet("/api/file", (string path) =>
		{
			if (!File.Exists(path))
			{
				return Results.NotFound(new { error = "File not found." });
			}

			FileInfo info = new(path);
			if (info.Length > 4 * 1024 * 1024)
			{
				return Results.BadRequest(new { error = "File too large to display." });
			}

			return Results.Text(File.ReadAllText(path), "text/plain; charset=utf-8");
		});

		Console.WriteLine("UnityClawer GUI  ->  http://127.0.0.1:5099");
		Console.WriteLine($"workspace: {workspaceRoot}");
		app.Run();
	}

	private static string ResolveWorkspaceRoot(string[] args)
	{
		for (int i = 0; i < args.Length - 1; i++)
		{
			if (args[i] is "--workspace")
			{
				return Path.GetFullPath(args[i + 1]);
			}
		}

		// Walk up from the binary until the solution root is found.
		DirectoryInfo? directory = new(AppContext.BaseDirectory);
		while (directory is not null)
		{
			if (File.Exists(Path.Combine(directory.FullName, "UnityClawer.slnx")))
			{
				return directory.FullName;
			}

			directory = directory.Parent;
		}

		return Directory.GetCurrentDirectory();
	}

	private static readonly Regex TypeDeclaration = new(
		@"\b(?:class|struct|enum|interface|record)\s+([A-Za-z_][A-Za-z0-9_]*)",
		RegexOptions.Compiled);

	private static HashSet<string> CollectTypeNames(string root, string pattern, bool skipEditorFolders)
	{
		HashSet<string> names = new(StringComparer.Ordinal);

		foreach (string file in Directory.EnumerateFiles(root, pattern, SearchOption.AllDirectories))
		{
			if (skipEditorFolders &&
				file.Contains($"{Path.DirectorySeparatorChar}Editor{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase))
			{
				continue;
			}

			try
			{
				foreach (Match match in TypeDeclaration.Matches(File.ReadAllText(file)))
				{
					names.Add(match.Groups[1].Value);
				}
			}
			catch (IOException)
			{
				// Unreadable files simply do not contribute type names.
			}
		}

		return names;
	}
}

internal sealed record RunRequest(
	string Input,
	string? Output,
	string? Profile,
	string? Tools,
	bool Resume,
	bool Deep,
	string? GhidraHeap,
	int TimeoutMinutes);

internal sealed class RunState
{
	private readonly ConcurrentQueue<string> log = new();
	private Process? process;
	private string outputDirectory = string.Empty;
	private DateTimeOffset? startedAt;
	private int? exitCode;

	public bool IsRunning => process is { HasExited: false };

	public async Task StartAsync(string workingDirectory, List<string> arguments, string output)
	{
		while (log.TryDequeue(out _))
		{
		}

		outputDirectory = output;
		startedAt = DateTimeOffset.Now;
		exitCode = null;

		ProcessStartInfo startInfo = new()
		{
			FileName = "dotnet",
			WorkingDirectory = workingDirectory,
			RedirectStandardOutput = true,
			RedirectStandardError = true,
			UseShellExecute = false,
			StandardOutputEncoding = Encoding.UTF8,
			StandardErrorEncoding = Encoding.UTF8,
		};

		startInfo.ArgumentList.Add("run");
		startInfo.ArgumentList.Add("--project");
		startInfo.ArgumentList.Add(Path.Combine(workingDirectory, "src", "UnityClawer.Cli", "UnityClawer.Cli.csproj"));
		startInfo.ArgumentList.Add("-c");
		startInfo.ArgumentList.Add("Release");
		startInfo.ArgumentList.Add("--no-build");
		startInfo.ArgumentList.Add("--");
		foreach (string argument in arguments)
		{
			startInfo.ArgumentList.Add(argument);
		}

		Append($"$ unityclawer {string.Join(' ', arguments)}");

		Process started = new() { StartInfo = startInfo, EnableRaisingEvents = true };
		started.OutputDataReceived += (_, e) => Append(e.Data);
		started.ErrorDataReceived += (_, e) => Append(e.Data);
		started.Exited += (_, _) =>
		{
			exitCode = started.ExitCode;
			Append($"--- finished with exit code {started.ExitCode} ---");
		};

		started.Start();
		started.BeginOutputReadLine();
		started.BeginErrorReadLine();
		process = started;

		await Task.CompletedTask;
	}

	public void Stop()
	{
		try
		{
			if (process is { HasExited: false })
			{
				process.Kill(entireProcessTree: true);
				Append("--- stopped by user ---");
			}
		}
		catch (InvalidOperationException)
		{
			// The process already exited between the check and the kill.
		}
	}

	public object Snapshot()
	{
		string[] lines = log.ToArray();
		return new
		{
			running = IsRunning,
			exitCode,
			startedAt,
			output = outputDirectory,
			log = lines.Length > 400 ? lines[^400..] : lines,
			stats = ReadStats(outputDirectory),
		};
	}

	private static object ReadStats(string output)
	{
		if (string.IsNullOrEmpty(output) || !Directory.Exists(output))
		{
			return new { csharp = 0, java = 0, smali = 0, pseudoC = 0 };
		}

		return new
		{
			csharp = CountFiles(Path.Combine(output, "unity_il2cpp"), "*.cs")
				+ CountFiles(Path.Combine(output, "unity_mono"), "*.cs"),
			java = CountFiles(Path.Combine(output, "android", "variants"), "*.java"),
			smali = CountFiles(Path.Combine(output, "android"), "*.smali"),
			pseudoC = CountFiles(Path.Combine(output, "native"), "*.c"),
		};
	}

	private static int CountFiles(string directory, string pattern)
	{
		try
		{
			return Directory.Exists(directory)
				? Directory.EnumerateFiles(directory, pattern, SearchOption.AllDirectories).Count()
				: 0;
		}
		catch (IOException)
		{
			return 0;
		}
	}

	private void Append(string? line)
	{
		if (string.IsNullOrEmpty(line))
		{
			return;
		}

		log.Enqueue(line);
		while (log.Count > 2000)
		{
			log.TryDequeue(out _);
		}
	}
}

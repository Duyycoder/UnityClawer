using System.Diagnostics;
using System.Text;
using UnityClawer.Core.Models;
using UnityClawer.Core.Projects;

namespace UnityClawer.Core.Backends;

/// <summary>
/// Produces the single folder the tool exists to deliver: readable code, arranged by owner.
/// </summary>
/// <remarks>
/// Runs last because it consumes what every other stage produced. It never fails the run:
/// if there is nothing to assemble it reports itself skipped, since an empty project folder
/// is not a reason to discard analysis output that did succeed.
/// </remarks>
public sealed class ProjectEmitBackend : IAnalysisBackend
{
    public string Id => "project";

    public bool IsApplicable(AnalysisContext context) =>
        RecoveredProjectEmitter.SourceRootsInPreferenceOrder(context.OutputDirectory)
            .Any(root => Directory.Exists(root.Path));

    public Task<BackendResult> ExecuteAsync(AnalysisContext context, CancellationToken cancellationToken)
    {
        DateTimeOffset startedAt = DateTimeOffset.UtcNow;
        Stopwatch stopwatch = Stopwatch.StartNew();
        string projectDirectory = Path.Combine(context.OutputDirectory, "project");

        RecoveredProjectEmitter emitter = new();
        ProjectEmitResult result = emitter.Emit(context.OutputDirectory, projectDirectory, cancellationToken);
        WriteReadme(context, projectDirectory, result);
        stopwatch.Stop();

        List<OutputArtifact> outputs =
        [
            new OutputArtifact
            {
                Path = Path.Combine(projectDirectory, "game"),
                Kind = "csharp-game",
                Count = result.GameFileCount,
            },
            new OutputArtifact
            {
                Path = Path.Combine(projectDirectory, "libraries"),
                Kind = "csharp-libraries",
                Count = result.LibraryFileCount,
            },
        ];

        return Task.FromResult(new BackendResult
        {
            Id = Id,
            Status = result.FilesWritten > 0 ? BackendStatus.Success : BackendStatus.Skipped,
            StartedAt = startedAt,
            Duration = stopwatch.Elapsed,
            Outputs = outputs,
        });
    }

    private static void WriteReadme(AnalysisContext context, string projectDirectory, ProjectEmitResult result)
    {
        IEnumerable<EmittedAssembly> game = result.Assemblies
            .Where(assembly => assembly.Owner == CodeOwner.Game)
            .OrderByDescending(assembly => assembly.FileCount);

        StringBuilder builder = new();
        builder.AppendLine("# Code phục hồi từ APK");
        builder.AppendLine();
        builder.AppendLine($"- Nguồn: `{Path.GetFileName(context.Inventory.Input.Path)}`");
        builder.AppendLine($"- Unity backend: {context.Detection.UnityBackend}");
        builder.AppendLine($"- Tổng số file C#: {result.FilesWritten:N0}");
        builder.AppendLine();
        builder.AppendLine("## Đọc ở đâu");
        builder.AppendLine();
        builder.AppendLine($"- `game/` — code của chính ứng dụng ({result.GameFileCount:N0} file). **Bắt đầu ở đây.**");
        builder.AppendLine($"- `libraries/` — SDK và asset đi kèm ({result.LibraryFileCount:N0} file), giữ lại để tra cứu.");
        builder.AppendLine("- `Recovered.slnx` — mở bằng Visual Studio hoặc Rider để nhảy giữa các class.");

        string javaRoot = Path.Combine(context.OutputDirectory, "android", "variants", "jadx-auto");
        if (Directory.Exists(javaRoot))
        {
            builder.AppendLine();
            builder.AppendLine("Code Java của tầng Android (launcher, SDK quảng cáo, thanh toán) nằm riêng ở");
            builder.AppendLine($"`{Path.GetRelativePath(projectDirectory, javaRoot).Replace('\\', '/')}` — không copy vào đây vì dung lượng lớn");
            builder.AppendLine("và không chứa logic gameplay.");
        }

        builder.AppendLine();

        if (game.Any())
        {
            builder.AppendLine("### Assembly của ứng dụng");
            builder.AppendLine();
            builder.AppendLine("| Assembly | Số file |");
            builder.AppendLine("|---|---:|");
            foreach (EmittedAssembly assembly in game)
            {
                builder.AppendLine($"| `{assembly.Name}` | {assembly.FileCount:N0} |");
            }

            builder.AppendLine();
        }

        builder.AppendLine("## Cần biết khi đọc");
        builder.AppendLine();
        if (context.Detection.UnityBackend is UnityBackendKind.Il2Cpp or UnityBackendKind.Mixed)
        {
            builder.AppendLine("Game build bằng IL2CPP: code C# đã bị biên dịch xuống mã máy, nên phần **thân hàm**");
            builder.AppendLine("được dựng lại chứ không phải source gốc. Ngược lại, **tên class, tên field, tên method**");
            builder.AppendLine("và **chuỗi ký tự** lấy trực tiếp từ metadata nên chính xác.");
            builder.AppendLine();
        }

        builder.AppendLine($"- {result.MarkersKept:N0} dòng `// il2cpp:` là dữ liệu mà decompiler không viết thành C# được");
        builder.AppendLine("  (chuỗi, kiểu, hàm được gọi). Đó là thông tin thật, đã tra ra tên, không phải lỗi.");
        builder.AppendLine($"- {result.DiagnosticsRemoved:N0} dòng ghi chú nội bộ của decompiler đã được xoá cho dễ đọc;");
        builder.AppendLine("  mỗi file có một dòng đầu ghi lại số lượng đã xoá.");
        if (result.DecompilationsWritten > 0)
        {
            builder.AppendLine($"- {result.DecompilationsWritten:N0} file `*.decompiled.txt` nằm cạnh file `.cs` cùng tên.");
            builder.AppendLine("  Đó là bản dịch từ mã máy cho những method mà Cpp2IL dựng không trọn. C# bên cạnh là");
            builder.AppendLine("  **cái đã được viết**, file này là **cái máy thật sự chạy** — khi hai bên khác nhau,");
            builder.AppendLine("  thường vì trình biên dịch đã nội tuyến (inline) hàm được gọi.");
        }

        if (result.SignatureOnlyTypes > 0)
        {
            builder.AppendLine($"- Thư mục `{RecoveredProjectEmitter.SignatureOnlyFolder}/` chứa {result.SignatureOnlyTypes:N0} class");
            builder.AppendLine("  không dựng được thân hàm; chỉ còn danh sách field và method — vẫn đủ để biết class đó có gì.");
        }

        builder.AppendLine("- Project chỉ để **đọc và tra cứu**, không build được: thiếu tham chiếu engine và");
        builder.AppendLine("  các kiểu đã bị strip khi build.");
        builder.AppendLine();
        builder.AppendLine("Chi tiết kỹ thuật từng bước nằm ở `../report.json` và `../logs/`.");

        Directory.CreateDirectory(projectDirectory);
        File.WriteAllText(
            Path.Combine(projectDirectory, "README.md"),
            builder.ToString(),
            new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
    }
}

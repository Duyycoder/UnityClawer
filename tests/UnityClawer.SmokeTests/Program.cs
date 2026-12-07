using System.IO.Compression;
using UnityClawer.Core;
using UnityClawer.Core.Detection;
using UnityClawer.Core.Exceptions;
using UnityClawer.Core.Il2Cpp;
using UnityClawer.Core.Ingestion;
using UnityClawer.Core.Models;
using UnityClawer.Core.Projects;
using UnityClawer.Core.Reporting;

namespace UnityClawer.SmokeTests;

internal static class Program
{
    public static async Task<int> Main()
    {
        string root = Path.Combine(Path.GetTempPath(), $"UnityClawerSmoke-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        try
        {
            await TestSingleApkAsync(root);
            await TestSplitCollisionAsync(root);
            await TestAabModulesAsync(root);
            await TestTraversalRejectedAsync(root);
            await TestEndToEndReportAsync(root);
            TestCodeOwnership();
            TestCodeCleaner();
            TestIl2CppHeaderConversion(root);
            await TestReportShowsRecoveryQualityAsync(root);
            TestGhidraBodyTranslation(root);
            TestProjectEmit(root);
            AiRewriteSmokeTests.Run();
            PackageFactsSmokeTests.Run(root);
            OverloadMatcherSmokeTests.Run();
            Console.WriteLine("All smoke tests passed.");
            return 0;
        }
        catch (Exception exception)
        {
            Console.Error.WriteLine(exception);
            return 1;
        }
        finally
        {
            if (Directory.Exists(root) && root.StartsWith(Path.GetTempPath(), StringComparison.OrdinalIgnoreCase))
            {
                Directory.Delete(root, recursive: true);
            }
        }
    }

    private static async Task TestSingleApkAsync(string root)
    {
        string apk = Path.Combine(root, "mono.apk");
        CreateZip(apk,
            ("classes.dex", [0x64, 0x65, 0x78, 0x0A]),
            ("AndroidManifest.xml", [0x03, 0x00, 0x08, 0x00]),
            ("assets/bin/Data/Managed/Assembly-CSharp.dll", [0x4D, 0x5A, 0x00]),
            ("lib/arm64-v8a/libplugin.so", [0x7F, 0x45, 0x4C, 0x46]));
        PackageInventory inventory = await IngestAsync(apk, Path.Combine(root, "single-out"));
        DetectionResult detection = await GameDetector.DetectAsync(inventory);
        Assert(inventory.Modules.Count == 1, "Single APK should create one module.");
        Assert(detection.DexCount == 1, "DEX was not detected.");
        Assert(detection.UnityBackend == UnityBackendKind.Mono, "Mono backend was not detected.");
        Assert(detection.NativeLibraryCount == 1, "Native library was not detected.");
    }

    private static async Task TestSplitCollisionAsync(string root)
    {
        string baseApk = Path.Combine(root, "base.apk");
        string featureApk = Path.Combine(root, "feature_chat.apk");
        CreateZip(baseApk, ("classes.dex", [1, 2, 3]));
        CreateZip(featureApk, ("classes.dex", [4, 5, 6]));
        string apks = Path.Combine(root, "game.apks");
        using (ZipArchive archive = ZipFile.Open(apks, ZipArchiveMode.Create))
        {
            archive.CreateEntryFromFile(baseApk, "splits/base.apk");
            archive.CreateEntryFromFile(featureApk, "splits/feature_chat.apk");
        }

        PackageInventory inventory = await IngestAsync(apks, Path.Combine(root, "split-out"));
        ArtifactRecord[] dexFiles = inventory.Artifacts.Where(artifact => artifact.Kind == ArtifactKind.Dex).ToArray();
        Assert(inventory.Modules.Count == 2, "APKS should preserve both modules.");
        Assert(dexFiles.Length == 2, "Both colliding classes.dex files must be preserved.");
        Assert(dexFiles.Select(artifact => artifact.ExtractedPath).Distinct(StringComparer.OrdinalIgnoreCase).Count() == 2,
            "Split DEX files were overlaid.");
    }

    private static async Task TestAabModulesAsync(string root)
    {
        string aab = Path.Combine(root, "game.aab");
        CreateZip(aab,
            ("base/dex/classes.dex", [1]),
            ("base/lib/arm64-v8a/libil2cpp.so", [0x7F, 0x45, 0x4C, 0x46]),
            ("base/assets/bin/Data/Managed/Metadata/global-metadata.dat", [0xAF, 0x1B, 0xB1, 0xFA]),
            ("feature_chat/dex/classes.dex", [2]));
        PackageInventory inventory = await IngestAsync(aab, Path.Combine(root, "aab-out"));
        DetectionResult detection = await GameDetector.DetectAsync(inventory);
        Assert(inventory.Modules.Any(module => module.Id == "base"), "AAB base module was lost.");
        Assert(inventory.Modules.Any(module => module.Id == "feature_chat"), "AAB feature module was lost.");
        Assert(detection.UnityBackend == UnityBackendKind.Il2Cpp, "IL2CPP AAB was not detected.");
        Assert(detection.DexCount == 2, "AAB module DEX files were not preserved.");
    }

    private static async Task TestTraversalRejectedAsync(string root)
    {
        string apk = Path.Combine(root, "traversal.apk");
        CreateZip(apk, ("../escape.txt", [1, 2, 3]));
        try
        {
            await IngestAsync(apk, Path.Combine(root, "traversal-out"));
        }
        catch (ExtractionException)
        {
            return;
        }

        throw new InvalidOperationException("Archive path traversal was not rejected.");
    }

    private static async Task TestEndToEndReportAsync(string root)
    {
        string apk = Path.Combine(root, "end-to-end.apk");
        CreateZip(apk,
            ("classes.dex", [0x64, 0x65, 0x78, 0x0A]),
            ("assets/bin/Data/Managed/Assembly-CSharp.dll", [0x4D, 0x5A, 0x00]));
        string output = Path.Combine(root, "end-to-end-out");
        AnalysisRunResult result = await new AnalysisOrchestrator().AnalyzeAsync(new AnalysisOptions
        {
            InputPath = apk,
            OutputDirectory = output,
            Profile = AnalysisProfile.Fast,
            ToolTimeout = TimeSpan.FromSeconds(5),
        });

        Assert(result.Status is AnalysisStatus.Success or AnalysisStatus.Partial, "End-to-end analysis unexpectedly failed.");
        Assert(File.Exists(Path.Combine(output, "inventory.json")), "inventory.json was not written.");
        Assert(File.Exists(Path.Combine(output, "report.json")), "report.json was not written.");
        Assert(File.Exists(Path.Combine(output, "report.html")), "report.html was not written.");
        Assert(File.Exists(Path.Combine(output, "manifest.json")), "manifest.json was not written.");
    }

    private static void TestIl2CppHeaderConversion(string root)
    {
        string directory = Path.Combine(root, "il2cpp-header");
        Directory.CreateDirectory(directory);
        string source = Path.Combine(directory, "il2cpp.h");
        string converted = Path.Combine(directory, "il2cpp_ghidra.h");
        File.WriteAllText(source,
            """
            struct BaseMono_Fields {
            	int32_t id;
            };
            struct Card_Fields : BaseMono_Fields {
            	struct CardSlot_o* _attachedSlot;
            	int32_t flags : 3;
            };
            """);

        string? result = Il2CppHeaderConverter.Convert(source, converted, CancellationToken.None);
        Assert(result == converted, "Conversion should report the file it wrote.");
        string[] lines = File.ReadAllLines(converted);

        Assert(lines.Any(line => line.Contains("typedef unsigned char uint8_t;", StringComparison.Ordinal)),
            "Fixed-width types the header never declares must be supplied.");

        int declaration = Array.FindIndex(lines, line => line.StartsWith("struct Card_Fields", StringComparison.Ordinal));
        Assert(declaration >= 0, "The struct declaration should survive conversion.");
        Assert(lines[declaration].TrimEnd().EndsWith('{'), "The C++ base clause should be gone.");
        Assert(lines[declaration + 1].Contains("BaseMono_Fields super;", StringComparison.Ordinal),
            "The base must be laid out first so inherited fields keep their offsets.");

        Assert(lines.Any(line => line.Contains("int32_t flags : 3;", StringComparison.Ordinal)),
            "A bit-field is not a base clause and must be left alone.");

        // Re-running is a no-op, because conversion is minutes of I/O on a real header.
        File.WriteAllText(converted, "sentinel");
        Il2CppHeaderConverter.Convert(source, converted, CancellationToken.None);
        Assert(File.ReadAllText(converted) == "sentinel", "A header newer than its source should be reused.");

        Assert(Il2CppHeaderConverter.Convert(Path.Combine(directory, "absent.h"), converted, CancellationToken.None) is null,
            "A missing header should report itself rather than throw.");
    }

    /// <summary>
    /// A run that finished is not a run that recovered anything, and the report has to say
    /// which one happened before anything else on the page.
    /// </summary>
    private static async Task TestReportShowsRecoveryQualityAsync(string root)
    {
        string output = Path.Combine(root, "quality-report");
        Directory.CreateDirectory(output);

        AnalysisReport report = new()
        {
            Profile = AnalysisProfile.Max,
            Inventory = new PackageInventory { Input = new InputDescriptor { Path = "game.apk", Kind = InputKind.Apk, Sha256 = "abc", Size = 1 } },
            Detection = new DetectionResult(),
            Backends =
            [
                new BackendResult
                {
                    Id = "il2cpp-metadata-map",
                    Status = BackendStatus.Success,
                    Metrics = { ["markersTotal"] = 1000, ["markersResolved"] = 731, ["stringLiteralsInlined"] = 42 },
                },
                new BackendResult
                {
                    Id = "ghidra-body-merge",
                    Status = BackendStatus.Success,
                    Metrics =
                    {
                        ["methodsExamined"] = 200,
                        ["bodiesAlreadyGood"] = 120,
                        ["bodiesReplaced"] = 5,
                        ["bodiesAnnotated"] = 60,
                        ["bodiesUnrecovered"] = 15,
                        ["companionFiles"] = 12,
                    },
                },
                new BackendResult
                {
                    Id = "project",
                    Status = BackendStatus.Success,
                    Outputs = [new OutputArtifact { Path = @"C:\out\project", Kind = "recovered-project" }],
                },
            ],
        };

        await ReportWriter.WriteReportAsync(output, report, CancellationToken.None);
        string html = await File.ReadAllTextAsync(Path.Combine(output, "report.html"));

        Assert(html.Contains("Recovery quality", StringComparison.Ordinal), "The report must lead with what was recovered.");
        Assert(html.IndexOf("Recovery quality", StringComparison.Ordinal) < html.IndexOf("Detection", StringComparison.Ordinal),
            "Quality belongs above the mechanics, because it is what the reader came for.");
        Assert(html.Contains("73.1%", StringComparison.Ordinal), $"Marker resolution should be shown as a rate.");
        Assert(html.Contains("92.5%", StringComparison.Ordinal), "Bodies accounted for should be shown as a rate.");
        Assert(html.Contains(@"C:\out\project", StringComparison.Ordinal),
            "The report must say where the code is; the output tree has a dozen directories.");
        Assert(html.Contains(".decompiled.txt", StringComparison.Ordinal),
            "The companion files should be named, since the C# points at them.");

        // A run with none of these stages says nothing rather than showing an empty table.
        AnalysisReport bare = new()
        {
            Profile = AnalysisProfile.Fast,
            Inventory = report.Inventory,
            Detection = new DetectionResult(),
        };
        await ReportWriter.WriteReportAsync(output, bare, CancellationToken.None);
        Assert(!(await File.ReadAllTextAsync(Path.Combine(output, "report.html"))).Contains("Recovery quality", StringComparison.Ordinal),
            "With nothing measured, the section should be absent rather than empty.");
    }

    private static void TestGhidraBodyTranslation(string root)
    {
        string directory = Path.Combine(root, "ghidra-translate");
        Directory.CreateDirectory(directory);
        string scriptJson = Path.Combine(directory, "script.json");

        // Shaped like Il2CppDumper's output: a reference type with a "__this" receiver, and a
        // value type without one, which is the case a "__this"-based mapping would miss.
        File.WriteAllText(scriptJson,
            """
            {
              "ScriptMethod": [
                {
                  "Address": 1,
                  "Name": "_BaseCode.CardMover$$AttachToSlot",
                  "Signature": "void _BaseCode_CardMover__AttachToSlot (_BaseCode_CardMover_o* __this, _BaseCode_CardSlot_o* slot, const MethodInfo* method);"
                },
                {
                  "Address": 2,
                  "Name": "UnityEngine.Vector3$$Slerp",
                  "Signature": "UnityEngine_Vector3_o UnityEngine_Vector3__Slerp (UnityEngine_Vector3_o a, UnityEngine_Vector3_o b, float t, const MethodInfo* method);"
                },
                {
                  "Address": 3,
                  "Name": "_BaseCode.CardMover$$<Anim>b__0",
                  "Signature": "void _BaseCode_CardMover___Anim_b__0 (_BaseCode_CardMover_o* __this, const MethodInfo* method);"
                },
                {
                  "Address": 4,
                  "Name": "_BaseCode.CardSlot$$Clear",
                  "Signature": "void _BaseCode_CardSlot__Clear (_BaseCode_CardSlot_o* __this, const MethodInfo* method);"
                }
              ]
            }
            """);

        Il2CppNameMap map = Il2CppNameMap.Load(scriptJson, CancellationToken.None);
        Assert(map.Count == 3, $"One entry per declaring type was expected, got {map.Count}.");
        Assert(map.Translate("_BaseCode_CardMover_o") == "_BaseCode.CardMover", "Reference types map from the function name.");
        Assert(map.Translate("_BaseCode_CardMover_Fields") == "_BaseCode.CardMover", "Every struct suffix maps to the same type.");
        Assert(map.Translate("UnityEngine_Vector3_o") == "UnityEngine.Vector3",
            "A value type has no receiver parameter and must still map.");
        Assert(map.TranslateShort("UnityEngine_Quaternion_o") is null,
            "A type the metadata never named is left alone rather than guessed.");

        // A lambda mangles to a name containing its own double underscore, which is why the
        // method half is reconstructed and matched instead of being cut at the last one.
        Assert(map.Translate("_BaseCode_CardMover_o") == "_BaseCode.CardMover",
            "A lambda must not shorten the type it belongs to.");

        GhidraBodyTranslator translator = new(map);
        TranslatedBody? translated = translator.Translate(
            """
            /* Function: _BaseCode.CardMover$$AttachToSlot @ 02c5e7ec */

            /* WARNING: Unknown calling convention */
            /* _BaseCode.CardMover$$AttachToSlot */

            void _BaseCode_CardMover__AttachToSlot
                           (_BaseCode_CardMover_o *__this,_BaseCode_CardSlot_o *slot,MethodInfo *method)

            {
              (__this->fields)._attachedSlot = slot;
              return;
            }
            """);

        Assert(translated is not null, "A managed method should translate.");
        Assert(translated!.Signature == "void AttachToSlot(CardSlot slot)",
            $"Receiver and MethodInfo should be dropped, got: {translated.Signature}");
        Assert(translated.Body.Contains("_attachedSlot = slot;", StringComparison.Ordinal),
            "The field access must survive as a plain field.");
        Assert(!translated.Body.Contains("__this", StringComparison.Ordinal), "The receiver hop should be gone.");
        Assert(!translated.Body.Contains("return;", StringComparison.Ordinal), "A void tail return is noise.");

        TranslatedBody? nullCast = translator.Translate(
            """
            /* Function: _BaseCode.CardMover$$Release @ 02c57fcc */

            void _BaseCode_CardMover__Release(_BaseCode_CardMover_o *__this,MethodInfo *method)

            {
              (__this->fields)._attachedSlot = (_BaseCode_CardSlot_o *)0x0;
              return;
            }
            """);
        Assert(nullCast!.Body.Contains("_attachedSlot = null;", StringComparison.Ordinal),
            $"A cast null pointer is null, got: {nullCast.Body}");

        Assert(translator.Translate("/* Function: memcpy @ 0011 */\n\nvoid memcpy(void *a)\n\n{\n  return;\n}") is null,
            "A function with no managed name is not a method and must be skipped.");

        // A guard that sets the flag it tests provably runs once, so it is initialisation.
        TranslatedBody? guarded = translator.Translate(
            "/* Function: _BaseCode.CardMover$$Tick @ 03 */\n\n"
            + "void _BaseCode_CardMover__Tick(_BaseCode_CardMover_o *__this,MethodInfo *method)\n\n"
            + "{\n"
            + "  undefined8 uVar1;\n"
            + "  if ((bRam000000000627ba58 & 1) == 0) {\n"
            + "    func_0x0290a820(PTR_DAT_05ebd090);\n"
            + "    bRam000000000627ba58 = 1;\n"
            + "  }\n"
            + "  (__this->fields)._cardFloorIndex = 1;\n"
            + "}\n");
        Assert(!guarded!.Body.Contains("bRam", StringComparison.Ordinal),
            $"A self-setting run-once guard is runtime boilerplate, got: {guarded.Body}");
        Assert(guarded.Body.Contains("_cardFloorIndex = 1;", StringComparison.Ordinal),
            "Removing the guard must not disturb the code around it.");
        Assert(!guarded.Body.Contains("undefined8 uVar1;", StringComparison.Ordinal),
            "An invented local declaration is noise.");

        // "return bVar1;" has the shape of a declaration, and "iVar2 = 5;" that of a register move.
        TranslatedBody? returning = translator.Translate(
            "/* Function: _BaseCode.CardMover$$Count @ 05 */\n\n"
            + "int32_t _BaseCode_CardMover__Count(_BaseCode_CardMover_o *__this,int32_t max,MethodInfo *method)\n\n"
            + "{\n  int32_t iVar2;\n  int32_t iVar3;\n  iVar3 = 9;\n  iVar2 = max;\n  if (5 < max) {\n    iVar2 = 5;\n  }\n  return iVar2;\n}\n");
        Assert(returning!.Body.Contains("return iVar2;", StringComparison.Ordinal)
            && returning.Body.Contains("iVar2 = 5;", StringComparison.Ordinal),
            $"A value the method returns must survive, got: {returning.Body}");
        Assert(!returning.Body.Contains("iVar3", StringComparison.Ordinal), "A local nothing reads is noise.");

        // Only the first field's address is passed, but the callee reads the second one too.
        TranslatedBody? onStack = translator.Translate(
            "/* Function: _BaseCode.CardMover$$Show @ 06 */\n\n"
            + "void _BaseCode_CardMover__Show(_BaseCode_CardMover_o *__this,void *popup,void *data,MethodInfo *method)\n\n"
            + "{\n  p_Stack_58 = popup;\n  pIStack_50 = data;\n  Push(&p_Stack_58);\n}\n");
        Assert(onStack!.Body.Contains("pIStack_50 = data;", StringComparison.Ordinal),
            $"A struct field written on the stack must survive, got: {onStack.Body}");

        TestImageBaseMeasurement(directory);
        TestBodyMerge(directory, translator);
        TestGeneratedMembersAreMerged(directory, translator);
        TestBoilerplateIsRemoved();

        // The same shape without the assignment says nothing, so it stays.
        TranslatedBody? unexplained = translator.Translate(
            "/* Function: _BaseCode.CardMover$$Peek @ 04 */\n\n"
            + "void _BaseCode_CardMover__Peek(_BaseCode_CardMover_o *__this,MethodInfo *method)\n\n"
            + "{\n"
            + "  if ((bRam000000000627ba58 & 1) == 0) {\n"
            + "    func_0x0290a820(PTR_DAT_05ebd090);\n"
            + "  }\n"
            + "}\n");
        Assert(unexplained!.Body.Contains("bRam", StringComparison.Ordinal),
            "A guard that never sets its flag is not accounted for and must be kept.");
    }

    /// <summary>
    /// The image base decides every address lookup, so it is measured from agreeing evidence
    /// rather than assumed — including where the evidence is not usable.
    /// </summary>
    private static void TestImageBaseMeasurement(string root)
    {
        string path = Path.Combine(root, "image-base-script.json");

        // A generic method compiled once is listed at several addresses under one name. Using
        // it would contradict every honest pair and reject a base that is plainly measurable.
        File.WriteAllText(path,
            """
            {
              "ScriptMethod": [
                { "Address": 100, "Name": "_BaseCode.CardMover$$Init", "Signature": "void _BaseCode_CardMover__Init (_BaseCode_CardMover_o* __this);" },
                { "Address": 200, "Name": "_BaseCode.CardMover$$Tick", "Signature": "void _BaseCode_CardMover__Tick (_BaseCode_CardMover_o* __this);" },
                { "Address": 300, "Name": "System.List$$Add", "Signature": "void System_List__Add (System_List_o* __this);" },
                { "Address": 400, "Name": "System.List$$Add", "Signature": "void System_List__Add (System_List_o* __this);" }
              ]
            }
            """);

        Il2CppScriptIndex script = Il2CppScriptIndex.Load(path);
        ulong? measured = GhidraSymbolTable.MeasureImageBase(
            [("_BaseCode.CardMover$$Init", 0x100064), ("_BaseCode.CardMover$$Tick", 0x1000C8), ("System.List$$Add", 0x100190)],
            script);
        Assert(measured == 0x100000, $"The base should be measured as 0x100000, got {measured?.ToString("X") ?? "null"}.");

        // Two functions that genuinely disagree mean the evidence is unusable, and a guess
        // would name every address in the run wrongly rather than leave them unnamed.
        Assert(GhidraSymbolTable.MeasureImageBase(
            [("_BaseCode.CardMover$$Init", 0x100064), ("_BaseCode.CardMover$$Tick", 0x2000C8)], script) is null,
            "Contradictory evidence must be refused, not averaged.");

        Assert(GhidraSymbolTable.MeasureImageBase([], script) is null, "No evidence yields no base.");
    }

    /// <summary>
    /// Merging depends on naming the type a method is declared in, which is brace tracking
    /// over a file where the declaration and its opening brace are on separate lines.
    /// </summary>
    private static void TestBodyMerge(string root, GhidraBodyTranslator translator)
    {
        string decompiled = Path.Combine(root, "decompiled");
        string mapped = Path.Combine(root, "mapped");
        string merged = Path.Combine(root, "merged");
        Directory.CreateDirectory(decompiled);
        Directory.CreateDirectory(mapped);

        File.WriteAllText(Path.Combine(decompiled, "attach.c"),
            "/* Function: _BaseCode.CardMover$$AttachToSlot @ 02c5e7ec */\n\n"
            + "void _BaseCode_CardMover__AttachToSlot(_BaseCode_CardMover_o *__this,_BaseCode_CardSlot_o *slot,MethodInfo *method)\n\n"
            + "{\n  (__this->fields)._attachedSlot = slot;\n  return;\n}\n");

        // Three more shapes of failure that carry no "// il2cpp:" marker.
        File.WriteAllText(Path.Combine(decompiled, "numbered.c"),
            "/* Function: _BaseCode.CardMover$$Numbered @ 01 */\n\n"
            + "void _BaseCode_CardMover__Numbered(_BaseCode_CardMover_o *__this,MethodInfo *method)\n\n"
            + "{\n  (__this->fields)._cardFloorIndex = 7;\n}\n");
        File.WriteAllText(Path.Combine(decompiled, "complained.c"),
            "/* Function: _BaseCode.CardMover$$Complained @ 02 */\n\n"
            + "void _BaseCode_CardMover__Complained(_BaseCode_CardMover_o *__this,MethodInfo *method)\n\n"
            + "{\n  (__this->fields)._cardFloorIndex = 9;\n}\n");
        File.WriteAllText(Path.Combine(decompiled, "lost.c"),
            "/* Function: _BaseCode.CardMover$$Lost @ 03 */\n\n"
            + "void _BaseCode_CardMover__Lost(_BaseCode_CardMover_o *__this,MethodInfo *method)\n\n"
            + "{\n  (__this->fields)._cardFloorIndex = 1;\n  (__this->fields)._attachedSlot = null;\n"
            + "  (__this->fields)._prevAttachedSlot = null;\n}\n");
        File.WriteAllText(Path.Combine(decompiled, "genuinely-empty.c"),
            "/* Function: _BaseCode.CardMover$$Awake @ 04 */\n\n"
            + "void _BaseCode_CardMover__Awake(_BaseCode_CardMover_o *__this,MethodInfo *method)\n\n"
            + "{\n  return;\n}\n");

        // Shaped like the recovered C#: a namespace, a class, and a nested compiler-generated
        // class ahead of the method — the nesting is what a naive brace count gets wrong.
        File.WriteAllText(Path.Combine(mapped, "CardMover.cs"),
            """
            namespace _BaseCode
            {
            	public class CardMover : BaseMono
            	{
            		private sealed class <>c__DisplayClass39_0
            		{
            			internal void <Anim>b__0()
            			{
            			}
            		}

            		public void AttachToSlot(CardSlot slot)
            		{
            			// il2cpp: unresolved field load on v39 (+0xB8, type unknown)
            			object obj = 0;
            		}

            		public void AlreadyFine(CardSlot slot)
            		{
            			_prevAttachedSlot = slot;
            		}

            		public void Numbered()
            		{
            			object obj3 = 0;
            		}

            		public void Complained()
            		{
            			//IL_0010: Expected O, but got I4
            			//IL_002a: Expected I4, but got O
            		}

            		public void Lost()
            		{
            		}

            		public void Awake()
            		{
            		}
            	}
            }
            """);

        GhidraBodyIndex index = GhidraBodyIndex.Build(decompiled, translator, CancellationToken.None);
        Assert(index.Count == 5, $"Five decompiled methods were expected, got {index.Count}.");

        BodyMergeStatistics statistics = new RecoveredBodyMerger(index)
            .MergeDirectory(mapped, merged, CancellationToken.None);

        // Marker, numbered placeholder, nothing-but-complaints, and silently lost body: each
        // says nothing at all, so the decompilation cannot be worse and takes over.
        Assert(statistics.MethodsReplaced == 4,
            $"Four empty accounts should be replaced; replaced {statistics.MethodsReplaced}.");
        // Good C#, a genuinely empty method, and the nested lambda no decompilation covers.
        Assert(statistics.MethodsAlreadyClean == 3,
            $"Bodies with no evidence against them are kept; kept {statistics.MethodsAlreadyClean}.");

        string result = File.ReadAllText(Path.Combine(merged, "CardMover.cs"));
        Assert(result.Contains("_attachedSlot = slot;", StringComparison.Ordinal), "The recovered body should be in place.");
        Assert(!result.Contains("// il2cpp: unresolved", StringComparison.Ordinal), "The unresolved body should be gone.");
        Assert(result.Contains("_prevAttachedSlot = slot;", StringComparison.Ordinal), "The clean body must survive untouched.");
        Assert(result.Contains("public void AttachToSlot(CardSlot slot)", StringComparison.Ordinal),
            "The C# declaration is kept; only the body comes from Ghidra.");
        Assert(!result.Contains("object obj3 = 0;", StringComparison.Ordinal),
            "A numbered placeholder is a failure signal even with no marker.");
        Assert(!result.Contains("//IL_0010: Expected", StringComparison.Ordinal),
            "A body that is only decompiler complaints holds no code.");
        Assert(result.Contains("_cardFloorIndex = 1;", StringComparison.Ordinal),
            "An empty body must give way when real code was compiled at that address.");

        // The genuinely empty method keeps its empty body: Ghidra found nothing there either.
        int awake = result.IndexOf("public void Awake()", StringComparison.Ordinal);
        Assert(awake > 0 && !result[awake..].Contains("_cardFloorIndex", StringComparison.Ordinal),
            "A method that really is empty must be left empty.");

        TestPartialBodyIsAnnotatedNotReplaced(root, translator);
        TestStubBodyIsReplaced(root, translator);
        TestClearerDecompilerIsChosen(root, translator);
    }

    /// <summary>
    /// A body that recovered something keeps it, because which account is closer to the
    /// source varies by method and the compiler's inlining is what makes it vary.
    /// </summary>
    /// <summary>
    /// A Cpp2IL build that emits no bodies writes "throw null;" everywhere; the machine-code
    /// body must replace that stub rather than be filed beside it.
    /// </summary>
    private static void TestStubBodyIsReplaced(string root, GhidraBodyTranslator translator)
    {
        string decompiled = Path.Combine(root, "stub-decompiled");
        string mapped = Path.Combine(root, "stub-mapped");
        string merged = Path.Combine(root, "stub-merged");
        Directory.CreateDirectory(decompiled);
        Directory.CreateDirectory(mapped);
        File.WriteAllText(Path.Combine(decompiled, "colour.c"),
            "/* Function: _BaseCode.SaveCardData$$GetColorId @ 05 */\n\n"
            + "int32_t _BaseCode_SaveCardData__GetColorId(_BaseCode_SaveCardData_o *__this,int32_t tier,MethodInfo *method)\n\n"
            + "{\n  iVar7 = tier + -1;\n  iVar2 = iVar7 / iVar1;\n  return iVar7 - iVar2 * iVar1;\n}\n");
        File.WriteAllText(Path.Combine(mapped, "SaveCardData.cs"),
            "namespace _BaseCode\n{\n\tpublic class SaveCardData\n\t{\n\t\tpublic int GetColorId(int tier)\n\t\t{\n\t\t\tthrow null;\n\t\t}\n\t}\n}\n");

        BodyMergeStatistics statistics = new RecoveredBodyMerger(GhidraBodyIndex.Build(decompiled, translator, CancellationToken.None))
            .MergeDirectory(mapped, merged, CancellationToken.None);
        string csharp = File.ReadAllText(Path.Combine(merged, "SaveCardData.cs"));
        Assert(statistics.MethodsReplaced == 1, $"A throw-null stub should be replaced; replaced {statistics.MethodsReplaced}.");
        Assert(!csharp.Contains("throw null", StringComparison.Ordinal), "The stub should be gone from the C#.");
        Assert(csharp.Contains("tier + -1", StringComparison.Ordinal), "The decompiled statements should be inline.");
    }

    /// <summary>kuna's body replaces Ghidra's only when it jumps less and leaves nothing out.</summary>
    private static void TestClearerDecompilerIsChosen(string root, GhidraBodyTranslator translator)
    {
        string ghidra = Path.Combine(root, "two-decompilers");
        string kuna = ghidra + "-kuna";
        Directory.CreateDirectory(ghidra);
        Directory.CreateDirectory(kuna);
        void Write(string method, string address, string fromGhidra, string fromKuna)
        {
            string banner = $"/* Function: Game.Deck$${method} @ {address} */\n";
            const string Signature = "void f(Game_Deck_o *__this,MethodInfo *method)\n";
            File.WriteAllText(Path.Combine(ghidra, method + ".c"), $"{banner}\n{Signature}\n{{\n{fromGhidra}}}\n");
            File.WriteAllText(Path.Combine(kuna, method + ".c"), $"{banner}/* Kuna v1.1014 */\n{Signature}{{\n{fromKuna}}}\n");
        }

        const string Jumping = "  if (bVar1 == 0) goto LAB_01;\n  Deal(pVar2,3);\nLAB_01:\n  return;\n";
        Write("Clearer", "10", Jumping, "  if (v1) // branch-flip\n    Deal(v2,3);\n");
        Write("LosesArgument", "20", Jumping, "  if (v1)\n    Deal(v2);\n");
        Write("LosesResult", "21", Jumping.Replace("Deal(", "iVar9 = Deal("), "  if (v1)\n    Deal(v2,3);\n");
        Write("OtherNumber", "22", Jumping, "  if (v1)\n    Deal(v2,30);\n");
        Write("LosesRepeat", "23", Jumping.Replace("LAB_01:\n", "  Deal(pVar2,3);\nLAB_01:\n"), "  if (v1)\n    Deal(v2,3);\n");
        Write("NoJumps", "30", "  Deal(pVar2,3);\n", "  Deal(v2,3);\n");
        Write("VirtualTail", "40",
            "  (*(pVar1->klass->vtable)._13_Flip.methodPtr)\n            (pVar1,(pVar1->klass->vtable)._13_Flip.method);\n",
            "  return;\n");

        GhidraBodyIndex index = GhidraBodyIndex.Build(ghidra, translator, CancellationToken.None);
        string Body(string method) => index.Find("Game.Deck", method)!.Body;
        Assert(index.FromKuna == 1, $"Only the clearer body should come from kuna, got {index.FromKuna}.");
        Assert(!Body("Clearer").Contains("goto", StringComparison.Ordinal), $"kuna's body has no jump, got: {Body("Clearer")}");
        Assert(Body("LosesArgument").Contains("Deal(pVar2,3)", StringComparison.Ordinal), "A body that lost an argument must not be used.");
        foreach (string wrong in new[] { "LosesResult", "OtherNumber", "LosesRepeat" })
        {
            Assert(Body(wrong).Contains("goto", StringComparison.Ordinal), $"{wrong} must keep Ghidra's body.");
        }

        // The unread assignment is removed later, and the call after it is not conditional.
        string braced = KunaDialect.ToGhidra("/* Kuna v1.1014 */\n{\n  int v9; // w0\n  if (v1)\n    v9 = 5;\n  else\n    v9 = 6;\n  Deal(v2,3);\n}\n");
        Assert(braced.Contains("if (uVar1) {\n    iVar9 = 5;\n  }\n  else {\n    iVar9 = 6;\n  }\n  Deal(", StringComparison.Ordinal),
            $"Single statements need braces, got: {braced}");
        Assert(Body("VirtualTail").Contains("pVar1.Flip();", StringComparison.Ordinal), $"A virtual call split over two lines is still one call, got: {Body("VirtualTail")}");
    }

    /// <summary>Runtime helpers have no names, so they are recognised by how the export uses them.</summary>
    private static void TestBoilerplateIsRemoved()
    {
        const string Body =
            "{\n"
            + "  puVar1 = PTR_DAT_0a;\n"
            + "  if (*(int *)(*(long *)puVar1 + 0xe4) == 0) {\n    thunk_FUN_01(*(long *)puVar1);\n  }\n"
            + "  pVar2 = (Deck_o *)thunk_FUN_02(*(undefined8 *)puVar1);\n"
            + "  Deck___ctor(pVar2,7,(MethodInfo *)0x0);\n"
            + "  pVar3 = (Action_o *)thunk_FUN_02(*(undefined8 *)PTR_DAT_0b);\n"
            + "  uVar4 = *(undefined8 *)PTR_DAT_0c;\n"
            + "  Action___ctor();\n"
            + "  while (true) {\n    puVar1 = PTR_DAT_0d;\n  }\n"
            + "  Use(puVar1);\n"
            + "                    /* WARNING: Subroutine does not return */\n"
            + "  FUN_03();\n}\n";
        string? DataAt(string slot) => slot switch
        {
            "PTR_DAT_0a" => "TypeInfo(Deck)",
            "PTR_DAT_0b" => "TypeInfo(System.Action)",
            "PTR_DAT_0c" => "MethodInfo(Deck.OnDeal())",
            _ => null,
        };

        string result = Il2CppBoilerplate.Learn(Enumerable.Repeat(Body, 20)).Strip(Body, DataAt);
        Assert(result.Contains("pVar2 = new Deck(7);", StringComparison.Ordinal), $"An allocation and its constructor are one expression, got: {result}");
        Assert(result.Contains("pVar3 = Deck.OnDeal;", StringComparison.Ordinal), $"A delegate is written as its method, got: {result}");
        Assert(result.Contains("throw new NullReferenceException();", StringComparison.Ordinal), $"The null check should be readable, got: {result}");
        Assert(!result.Contains("FUN_", StringComparison.Ordinal), $"No runtime helper should remain, got: {result}");
        Assert(result.Contains("Use(puVar1);", StringComparison.Ordinal), $"After a loop that sets it again the value is not certain, got: {result}");

        // A slot held in a stack local must not stop the merge when a loop follows.
        Il2CppBoilerplate.Learn([]).Strip("{\n  puStack_1a8 = PTR_DAT_0a;\n  do {\n  } while (true);\n}\n", DataAt);

        Assert(Il2CppBoilerplate.Learn([Body]).Strip(Body, DataAt).Contains("FUN_03();", StringComparison.Ordinal),
            "One use is not enough evidence to name a helper.");
    }

    /// <summary>
    /// Constructors, accessors, closures and explicit interface methods are named differently in
    /// C#, the metadata and Ghidra's export; the address is what ties the three together.
    /// </summary>
    private static void TestGeneratedMembersAreMerged(string root, GhidraBodyTranslator translator)
    {
        string decompiled = Path.Combine(root, "generated-decompiled");
        string mapped = Path.Combine(root, "generated-mapped");
        string merged = Path.Combine(root, "generated-merged");
        Directory.CreateDirectory(decompiled);
        Directory.CreateDirectory(mapped);

        (string Metadata, string Exported)[] methods =
        [
            ("Game.Deck<object>$$.ctor", "Game.Deck_object_$$.ctor"),
            ("Game.Deck<object>$$get_Size", "Game.Deck_object_$$get_Size"),
            ("Game.Deck<object>$$System.IDisposable.Dispose", "Game.Deck_object_$$System.IDisposable.Dispose"),
            ("Game.Deck<object>.<>c__DisplayClass1_0$$<Deal>g__Next|0", "Game.Deck_object_.__c__DisplayClass1_0$$_Deal_g__Next_0"),
        ];
        Dictionary<ulong, string> entries = [];
        for (int index = 0; index < methods.Length; index++)
        {
            ulong address = (ulong)(index + 1) * 16;
            entries[address] = methods[index].Metadata;
            File.WriteAllText(Path.Combine(decompiled, $"{index}.c"),
                $"/* Function: {methods[index].Exported} @ {address + 0x1000:x} */\n\nvoid f(void *__this,MethodInfo *method)\n\n"
                + $"{{\n  (__this->fields).mark = {index + 100};\n}}\n");
        }

        string scriptPath = Path.Combine(root, "generated-script.json");
        File.WriteAllText(scriptPath, System.Text.Json.JsonSerializer.Serialize(new
        {
            ScriptMethod = entries.Select(entry => new { Address = entry.Key, Name = entry.Value, Signature = "void f (void* __this, const MethodInfo* method);" }),
        }));
        File.WriteAllText(Path.Combine(mapped, "Deck.cs"),
            """
            namespace Game
            {
            	public class Deck<T> : IDisposable
            	{
            		private sealed class <>c__DisplayClass1_0
            		{
            			internal void <Deal>g__Next|0()
            			{
            				throw null;
            			}
            		}

            		public int Size
            		{
            			get
            			{
            				throw null;
            			}
            		}

            		public Deck()
            		{
            			throw null;
            		}

            		void IDisposable.Dispose()
            		{
            			throw null;
            		}
            	}
            }
            """);

        GhidraBodyIndex bodies = GhidraBodyIndex.Build(
            decompiled, translator, CancellationToken.None, OverloadSource.From(Il2CppScriptIndex.Load(scriptPath), 0x1000));
        Assert(bodies.Find("Game.Deck<T>", ".ctor", "") is not null, "The only constructor should be found.");
        Assert(bodies.Find("Game.Deck<T>", ".ctor", "int size") is null, "A different parameter count is a different overload.");
        Assert(bodies.Find("Game.Deck<T, U>", ".ctor", "") is null, "A different number of type arguments is a different type.");
        new RecoveredBodyMerger(bodies).MergeDirectory(mapped, merged, CancellationToken.None);
        string csharp = File.ReadAllText(Path.Combine(merged, "Deck.cs"));
        (string Declaration, int Mark)[] expected =
            [("g__Next|0()", 103), ("get\n", 101), ("public Deck()", 100), ("IDisposable.Dispose()", 102)];
        foreach ((string declaration, int mark) in expected)
        {
            int start = csharp.IndexOf(declaration, StringComparison.Ordinal);
            int found = start < 0 ? -1 : csharp.IndexOf("mark = ", start, StringComparison.Ordinal);
            Assert(found > 0 && csharp[found..].StartsWith($"mark = {mark};", StringComparison.Ordinal),
                $"{declaration.Trim()} should hold its own body ({mark}), got: {csharp}");
        }
    }

    private static void TestPartialBodyIsAnnotatedNotReplaced(string root, GhidraBodyTranslator translator)
    {
        string decompiled = Path.Combine(root, "partial-decompiled");
        string mapped = Path.Combine(root, "partial-mapped");
        string merged = Path.Combine(root, "partial-merged");
        Directory.CreateDirectory(decompiled);
        Directory.CreateDirectory(mapped);

        File.WriteAllText(Path.Combine(decompiled, "colour.c"),
            "/* Function: _BaseCode.SaveCardData$$GetColorId @ 05 */\n\n"
            + "int32_t _BaseCode_SaveCardData__GetColorId(_BaseCode_SaveCardData_o *__this,int32_t tier,MethodInfo *method)\n\n"
            + "{\n  iVar7 = tier + -1;\n  iVar2 = iVar7 / iVar1;\n  return iVar7 - iVar2 * iVar1;\n}\n");

        // The call survived Cpp2IL even though the receiver did not, and the machine code has
        // no call at all because the callee was inlined. Losing the call would lose the point.
        File.WriteAllText(Path.Combine(mapped, "SaveCardData.cs"),
            """
            namespace _BaseCode
            {
            	public class SaveCardData
            	{
            		public int GetColorId(int tier)
            		{
            			// il2cpp: MethodInfo _BaseCode.ConfigProvider.Get<ColorConfig>()
            			ColorConfig colorConfig = default(ColorConfig);
            			return colorConfig.GetIdByTier(tier);
            		}
            	}
            }
            """);

        GhidraBodyIndex index = GhidraBodyIndex.Build(decompiled, translator, CancellationToken.None);
        BodyMergeStatistics statistics = new RecoveredBodyMerger(index)
            .MergeDirectory(mapped, merged, CancellationToken.None);

        Assert(statistics.MethodsAnnotated == 1, $"The partial body should be annotated, not replaced; annotated {statistics.MethodsAnnotated}.");
        Assert(statistics.MethodsReplaced == 0, "A body that recovered a call must not be thrown away.");
        Assert(statistics.CompanionFilesWritten == 1, "The decompilation should be filed beside the type.");

        string csharp = File.ReadAllText(Path.Combine(merged, "SaveCardData.cs"));
        Assert(csharp.Contains("return colorConfig.GetIdByTier(tier);", StringComparison.Ordinal),
            "The recovered call must survive.");
        Assert(csharp.Contains("SaveCardData.decompiled.txt", StringComparison.Ordinal),
            "The method should point at the decompilation.");

        // Annotating consumes the declaration line and nothing else. Consuming one line too
        // many swallows the opening brace, which leaves a file that still reads plausibly and
        // no longer parses — so the braces are counted rather than eyeballed.
        Assert(csharp.Count(character => character == '{') == csharp.Count(character => character == '}'),
            "Annotation must leave the braces balanced.");
        int declaration = csharp.IndexOf("public int GetColorId(int tier)", StringComparison.Ordinal);
        Assert(declaration > 0, "The declaration should survive annotation.");
        Assert(csharp[declaration..].TrimStart()[..40].Contains('{', StringComparison.Ordinal),
            "The body's opening brace must still follow its declaration.");

        string companion = File.ReadAllText(Path.Combine(merged, "SaveCardData.decompiled.txt"));
        Assert(companion.Contains("_BaseCode.SaveCardData$$GetColorId", StringComparison.Ordinal),
            "The companion should name the method it decompiles.");
        Assert(companion.Contains("iVar7 - iVar2 * iVar1", StringComparison.Ordinal),
            "The companion should hold what the compiled method actually does.");
    }

    private static void TestCodeOwnership()
    {
        Assert(CodeOwnership.ClassifyAssembly("Assembly-CSharp") == CodeOwner.Game, "The default assembly is game code.");
        Assert(CodeOwnership.ClassifyAssembly("UnityEngine.CoreModule") == CodeOwner.Framework, "Engine assemblies are framework.");
        Assert(CodeOwnership.ClassifyAssembly("mscorlib") == CodeOwner.Framework, "BCL assemblies are framework.");
        Assert(CodeOwnership.ClassifyAssembly("Firebase.App") == CodeOwner.Library, "Known vendors are libraries.");
        Assert(CodeOwnership.ClassifyAssembly("DOTween") == CodeOwner.Library, "Middleware assemblies are libraries.");
        Assert(CodeOwnership.ClassifyAssembly("UniTask.Linq") == CodeOwner.Library, "Satellite assemblies follow their package.");
        Assert(CodeOwnership.ClassifyAssembly("spine-unity") == CodeOwner.Library, "Lowercase package assemblies are libraries.");
        Assert(CodeOwnership.ClassifyAssembly("__Generated") == CodeOwner.Framework, "Toolchain output is framework.");
        Assert(CodeOwnership.ClassifyAssembly("MyStudio.Gameplay") == CodeOwner.Game, "Unknown assemblies stay game code.");

        Assert(CodeOwnership.ClassifyNamespace(null) == CodeOwner.Game, "The global namespace is game code.");
        Assert(CodeOwnership.ClassifyNamespace("BestHTTP.SocketIO") == CodeOwner.Library, "Bundled SDK namespaces are libraries.");
        Assert(CodeOwnership.ClassifyNamespace("System.Text") == CodeOwner.Framework, "BCL namespaces are framework.");
        Assert(CodeOwnership.ClassifyNamespace("BaseCode.Ads") == CodeOwner.Game, "Unknown namespaces stay game code.");
        // A vendor entry must not swallow a namespace that merely shares its opening letters.
        Assert(CodeOwnership.ClassifyNamespace("Crystallize.Core") == CodeOwner.Game, "Vendor matching must be per segment.");
    }

    private static void TestCodeCleaner()
    {
        const string Source = """
            public void Run()
            {
            	//IL_0020: Expected O, but got I
            	// il2cpp: call Controllers$$Add<object>
            	int value = 1;
            }
            """;

        CleanResult cleaned = RecoveredCodeCleaner.Clean(Source);
        Assert(cleaned.DiagnosticsRemoved == 1, "The decompiler diagnostic was not removed.");
        Assert(cleaned.MarkersKept == 1, "The resolved marker was not counted.");
        Assert(!cleaned.Text.Contains("//IL_0020", StringComparison.Ordinal), "Diagnostic text survived cleaning.");
        Assert(cleaned.Text.Contains("Controllers.Add<object>", StringComparison.Ordinal), "The '$$' separator was not made readable.");
        Assert(cleaned.Text.Contains("int value = 1;", StringComparison.Ordinal), "Cleaning must not touch code.");
        Assert(cleaned.Text.StartsWith("// Recovered by UnityClawer", StringComparison.Ordinal), "The header was not written.");
    }

    private static void TestProjectEmit(string root)
    {
        string output = Path.Combine(root, "emit");
        string recovered = Path.Combine(output, "unity_il2cpp", "mapped_csharp", "arm64-v8a-abcdef12");
        WriteSource(Path.Combine(recovered, "Assembly-CSharp", "Player.cs"), "public class Player { }");
        WriteSource(Path.Combine(recovered, "Assembly-CSharp", "BaseCode", "Ads.cs"), "namespace BaseCode { public class Ads { } }");
        WriteSource(Path.Combine(recovered, "Assembly-CSharp", "BestHTTP", "Request.cs"), "namespace BestHTTP { public class Request { } }");
        WriteSource(Path.Combine(recovered, "mscorlib", "System", "String.cs"), "namespace System { public class String { } }");

        // The merge writes this beside the C# and the C# points at it by name, so it has to
        // travel with the file it belongs to; on its own the pointer leads nowhere.
        WriteSource(
            Path.Combine(recovered, "Assembly-CSharp", "Player.decompiled.txt"),
            "Player$$Update\nvoid Update() { _speed = 3; }");

        string projectDirectory = Path.Combine(output, "project");
        ProjectEmitResult result = new RecoveredProjectEmitter().Emit(output, projectDirectory, CancellationToken.None);

        Assert(File.Exists(Path.Combine(projectDirectory, "game", "Assembly-CSharp", "Player.cs")), "Namespace-less types belong to the game.");
        Assert(File.Exists(Path.Combine(projectDirectory, "game", "Assembly-CSharp", "BaseCode", "Ads.cs")), "Game namespaces belong to the game.");
        Assert(
            File.Exists(Path.Combine(projectDirectory, "libraries", "Assembly-CSharp", "BestHTTP", "Request.cs")),
            "A bundled SDK must be split out of the game assembly.");
        Assert(!Directory.Exists(Path.Combine(projectDirectory, "framework")), "Framework code is excluded by default.");
        Assert(File.Exists(Path.Combine(projectDirectory, "game", "Assembly-CSharp", "Assembly-CSharp.csproj")), "No project file was written.");
        Assert(File.Exists(Path.Combine(projectDirectory, "Recovered.slnx")), "No solution file was written.");
        Assert(result.GameFileCount == 2, $"Expected 2 game files, got {result.GameFileCount}.");
        Assert(result.LibraryFileCount == 1, $"Expected 1 library file, got {result.LibraryFileCount}.");

        string companion = Path.Combine(projectDirectory, "game", "Assembly-CSharp", "Player.decompiled.txt");
        Assert(File.Exists(companion), "The decompilation must follow the C# it belongs to.");
        Assert(File.ReadAllText(companion).Contains("_speed = 3;", StringComparison.Ordinal),
            "The decompilation is a record of the machine code and must be copied verbatim.");
        Assert(result.DecompilationsWritten == 1,
            $"Expected 1 decompilation written, got {result.DecompilationsWritten}.");
        Assert(result.GameFileCount == 2, "A decompilation is not a source file and must not be counted as one.");
    }

    private static void WriteSource(string path, string content)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
    }

    private static async Task<PackageInventory> IngestAsync(string input, string output)
    {
        return await new ContainerIngestor(new ExtractionLimits()).IngestAsync(input, output);
    }

    private static void CreateZip(string path, params (string Name, byte[] Content)[] entries)
    {
        using ZipArchive archive = ZipFile.Open(path, ZipArchiveMode.Create);
        foreach ((string name, byte[] content) in entries)
        {
            ZipArchiveEntry entry = archive.CreateEntry(name);
            using Stream stream = entry.Open();
            stream.Write(content);
        }
    }

    private static void Assert(bool condition, string message)
    {
        if (!condition)
        {
            throw new InvalidOperationException(message);
        }
    }
}

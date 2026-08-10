using System.IO.Compression;
using UnityClawer.Core.Detection;
using UnityClawer.Core.Exceptions;
using UnityClawer.Core.Models;
using UnityClawer.Core.Utilities;

namespace UnityClawer.Core.Ingestion;

public sealed class ContainerIngestor(ExtractionLimits limits)
{
    private int _entryCount;
    private long _totalBytes;

    public async Task<PackageInventory> IngestAsync(
        string inputPath,
        string rawOutputDirectory,
        CancellationToken cancellationToken = default)
    {
        string fullInputPath = Path.GetFullPath(inputPath);
        InputKind inputKind = DetectInputKind(fullInputPath);

        if (inputKind == InputKind.Unknown)
        {
            throw new FileNotFoundException($"Input does not exist or has an unsupported format: {fullInputPath}");
        }

        Directory.CreateDirectory(rawOutputDirectory);
        string inputHash = inputKind == InputKind.Directory
            ? await Hashing.Sha256DirectoryAsync(fullInputPath, cancellationToken)
            : await Hashing.Sha256FileAsync(fullInputPath, cancellationToken);
        long inputSize = inputKind == InputKind.Directory ? 0 : new FileInfo(fullInputPath).Length;

        PackageInventory inventory = new()
        {
            Input = new InputDescriptor
            {
                Path = fullInputPath,
                Kind = inputKind,
                Sha256 = inputHash,
                Size = inputSize,
            },
        };

        if (inputKind == InputKind.Directory)
        {
            await IngestDirectoryAsync(fullInputPath, rawOutputDirectory, inventory, cancellationToken);
            return inventory;
        }

        string containerDirectory = Path.Combine(rawOutputDirectory, "container");
        Directory.CreateDirectory(containerDirectory);
        string copiedInputPath = GetUniquePath(Path.Combine(containerDirectory, SafePaths.SanitizeSegment(Path.GetFileName(fullInputPath))));
        File.Copy(fullInputPath, copiedInputPath, overwrite: false);

        switch (inputKind)
        {
            case InputKind.Apk:
                await ExtractPackageModuleAsync(copiedInputPath, "base", inventory, rawOutputDirectory, cancellationToken);
                break;
            case InputKind.Apks:
            case InputKind.Xapk:
            case InputKind.Apkm:
                await ExtractNestedPackagesAsync(copiedInputPath, inventory, rawOutputDirectory, cancellationToken);
                break;
            case InputKind.Aab:
                await ExtractAabAsync(copiedInputPath, inventory, rawOutputDirectory, cancellationToken);
                break;
            case InputKind.Obb:
            case InputKind.Zip:
                await ExtractPackageModuleAsync(copiedInputPath, inputKind.ToString().ToLowerInvariant(), inventory, rawOutputDirectory, cancellationToken);
                break;
            default:
                throw new ExtractionException($"Unsupported input kind: {inputKind}");
        }

        return inventory;
    }

    public static InputKind DetectInputKind(string path)
    {
        if (Directory.Exists(path))
        {
            return InputKind.Directory;
        }

        if (!File.Exists(path))
        {
            return InputKind.Unknown;
        }

        return Path.GetExtension(path).ToLowerInvariant() switch
        {
            ".apk" => InputKind.Apk,
            ".apk+" => InputKind.Apks,
            ".apks" => InputKind.Apks,
            ".xapk" => InputKind.Xapk,
            ".apkm" => InputKind.Apkm,
            ".aab" => InputKind.Aab,
            ".obb" => InputKind.Obb,
            ".zip" => InputKind.Zip,
            _ => InputKind.Unknown,
        };
    }

    private async Task IngestDirectoryAsync(
        string inputDirectory,
        string rawOutputDirectory,
        PackageInventory inventory,
        CancellationToken cancellationToken)
    {
        string moduleId = "directory";
        string moduleRoot = Path.Combine(rawOutputDirectory, "modules", moduleId);
        Directory.CreateDirectory(moduleRoot);
        ModuleRecord module = new()
        {
            Id = moduleId,
            DisplayName = Path.GetFileName(inputDirectory),
            ExtractedRoot = moduleRoot,
            SourceDescription = inputDirectory,
        };
        inventory.Modules.Add(module);

        string[] files = Directory.GetFiles(inputDirectory, "*", SearchOption.AllDirectories);
        foreach (string sourcePath in files)
        {
            cancellationToken.ThrowIfCancellationRequested();
            FileInfo info = new(sourcePath);
            ReserveEntry(info.Length, info.Length, sourcePath);
            string relativePath = Path.GetRelativePath(inputDirectory, sourcePath).Replace('\\', '/');
            string targetPath = SafePaths.ResolveArchiveEntry(moduleRoot, relativePath);
            Directory.CreateDirectory(Path.GetDirectoryName(targetPath)!);
            File.Copy(sourcePath, targetPath, overwrite: false);
            await AddArtifactAsync(inventory, moduleId, relativePath, targetPath, cancellationToken);
        }
    }

    private async Task ExtractNestedPackagesAsync(
        string containerPath,
        PackageInventory inventory,
        string rawOutputDirectory,
        CancellationToken cancellationToken)
    {
        string packagesDirectory = Path.Combine(rawOutputDirectory, "packages");
        Directory.CreateDirectory(packagesDirectory);
        int packageCount = 0;

        using ZipArchive archive = ZipFile.OpenRead(containerPath);
        foreach (ZipArchiveEntry entry in archive.Entries)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!entry.FullName.EndsWith(".apk", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            ReserveEntry(entry.Length, entry.CompressedLength, entry.FullName);
            string packageName = SafePaths.SanitizeSegment(Path.GetFileName(entry.FullName));
            string packagePath = GetUniquePath(Path.Combine(packagesDirectory, packageName));
            await ExtractEntryToPathAsync(entry, packagePath, cancellationToken);
            string requestedId = SafePaths.SanitizeSegment(Path.GetFileNameWithoutExtension(packageName));
            string moduleId = MakeUniqueModuleId(inventory, requestedId);
            await ExtractPackageModuleAsync(packagePath, moduleId, inventory, rawOutputDirectory, cancellationToken);
            packageCount++;
        }

        if (packageCount == 0)
        {
            throw new ExtractionException("The split container did not contain any child APK files.");
        }
    }

    private async Task ExtractAabAsync(
        string bundlePath,
        PackageInventory inventory,
        string rawOutputDirectory,
        CancellationToken cancellationToken)
    {
        Dictionary<string, ModuleRecord> modules = new(StringComparer.OrdinalIgnoreCase);
        using ZipArchive archive = ZipFile.OpenRead(bundlePath);

        foreach (ZipArchiveEntry entry in archive.Entries)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (IsDirectoryEntry(entry))
            {
                continue;
            }

            string normalized = entry.FullName.Replace('\\', '/');
            string[] segments = normalized.Split('/', StringSplitOptions.RemoveEmptyEntries);
            string displayName = segments.Length > 1 ? segments[0] : "root";
            string relativePath = segments.Length > 1
                ? string.Join('/', segments.Skip(1))
                : segments[0];
            string requestedId = SafePaths.SanitizeSegment(displayName);

            if (!modules.TryGetValue(requestedId, out ModuleRecord? module))
            {
                string moduleId = MakeUniqueModuleId(inventory, requestedId);
                string moduleRoot = Path.Combine(rawOutputDirectory, "modules", moduleId);
                Directory.CreateDirectory(moduleRoot);
                module = new ModuleRecord
                {
                    Id = moduleId,
                    DisplayName = displayName,
                    ExtractedRoot = moduleRoot,
                    SourcePackagePath = bundlePath,
                    SourceDescription = $"{bundlePath}!/{displayName}",
                };
                modules.Add(requestedId, module);
                inventory.Modules.Add(module);
            }

            await ExtractArtifactEntryAsync(entry, module, relativePath, inventory, cancellationToken);
        }
    }

    private async Task ExtractPackageModuleAsync(
        string packagePath,
        string requestedModuleId,
        PackageInventory inventory,
        string rawOutputDirectory,
        CancellationToken cancellationToken)
    {
        string moduleId = MakeUniqueModuleId(inventory, requestedModuleId);
        string moduleRoot = Path.Combine(rawOutputDirectory, "modules", moduleId);
        Directory.CreateDirectory(moduleRoot);
        ModuleRecord module = new()
        {
            Id = moduleId,
            DisplayName = requestedModuleId,
            ExtractedRoot = moduleRoot,
            SourcePackagePath = packagePath,
            SourceDescription = packagePath,
        };
        inventory.Modules.Add(module);

        using ZipArchive archive = ZipFile.OpenRead(packagePath);
        foreach (ZipArchiveEntry entry in archive.Entries)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (IsDirectoryEntry(entry))
            {
                continue;
            }

            await ExtractArtifactEntryAsync(entry, module, entry.FullName, inventory, cancellationToken);
        }
    }

    private async Task ExtractArtifactEntryAsync(
        ZipArchiveEntry entry,
        ModuleRecord module,
        string logicalPath,
        PackageInventory inventory,
        CancellationToken cancellationToken)
    {
        ReserveEntry(entry.Length, entry.CompressedLength, entry.FullName);
        string targetPath = SafePaths.ResolveArchiveEntry(module.ExtractedRoot, logicalPath);
        targetPath = GetUniquePath(targetPath);
        await ExtractEntryToPathAsync(entry, targetPath, cancellationToken);
        await AddArtifactAsync(inventory, module.Id, logicalPath.Replace('\\', '/'), targetPath, cancellationToken);
    }

    private static async Task ExtractEntryToPathAsync(
        ZipArchiveEntry entry,
        string targetPath,
        CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(targetPath)!);
        await using Stream source = entry.Open();
        await using FileStream target = new(
            targetPath,
            FileMode.CreateNew,
            FileAccess.Write,
            FileShare.None,
            1024 * 1024,
            FileOptions.Asynchronous | FileOptions.SequentialScan);
        await source.CopyToAsync(target, cancellationToken);
    }

    private static async Task AddArtifactAsync(
        PackageInventory inventory,
        string moduleId,
        string logicalPath,
        string extractedPath,
        CancellationToken cancellationToken)
    {
        string sha256 = await Hashing.Sha256FileAsync(extractedPath, cancellationToken);
        ArtifactKind kind = ArtifactClassifier.Classify(logicalPath);
        inventory.Artifacts.Add(new ArtifactRecord
        {
            Id = $"{moduleId}:{Hashing.ShortStableId($"{logicalPath}|{sha256}")}",
            ModuleId = moduleId,
            RelativePath = logicalPath,
            ExtractedPath = extractedPath,
            Kind = kind,
            Sha256 = sha256,
            Size = new FileInfo(extractedPath).Length,
            Abi = ArtifactClassifier.GetAbi(logicalPath),
        });
    }

    private void ReserveEntry(long length, long compressedLength, string entryName)
    {
        _entryCount++;
        if (_entryCount > limits.MaxEntries)
        {
            throw new ExtractionException($"Archive exceeds the entry limit ({limits.MaxEntries:N0}).");
        }

        if (length < 0 || length > limits.MaxEntryBytes)
        {
            throw new ExtractionException($"Archive entry is too large: {entryName} ({length:N0} bytes).");
        }

        checked
        {
            _totalBytes += length;
        }

        if (_totalBytes > limits.MaxTotalBytes)
        {
            throw new ExtractionException($"Archive exceeds the total extraction limit ({limits.MaxTotalBytes:N0} bytes).");
        }

        if (compressedLength > 0 && length > 1024 * 1024)
        {
            double ratio = (double)length / compressedLength;
            if (ratio > limits.MaxCompressionRatio)
            {
                throw new ExtractionException($"Suspicious compression ratio for {entryName}: {ratio:N1}.");
            }
        }
    }

    private static bool IsDirectoryEntry(ZipArchiveEntry entry) =>
        entry.FullName.EndsWith('/') || entry.FullName.EndsWith('\\');

    private static string MakeUniqueModuleId(PackageInventory inventory, string requestedId)
    {
        string baseId = SafePaths.SanitizeSegment(requestedId);
        string candidate = baseId;
        int suffix = 2;
        while (inventory.Modules.Any(module => string.Equals(module.Id, candidate, StringComparison.OrdinalIgnoreCase)))
        {
            candidate = $"{baseId}-{suffix++}";
        }

        return candidate;
    }

    private static string GetUniquePath(string requestedPath)
    {
        if (!File.Exists(requestedPath) && !Directory.Exists(requestedPath))
        {
            return requestedPath;
        }

        string directory = Path.GetDirectoryName(requestedPath)!;
        string name = Path.GetFileNameWithoutExtension(requestedPath);
        string extension = Path.GetExtension(requestedPath);
        int suffix = 2;
        string candidate;
        do
        {
            candidate = Path.Combine(directory, $"{name}.__duplicate_{suffix++}{extension}");
        }
        while (File.Exists(candidate) || Directory.Exists(candidate));

        return candidate;
    }
}

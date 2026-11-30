using System.IO;
using System.Security.Cryptography;
using System.Text.Json;

namespace Lowbeam.App;

internal sealed class LocalTranscriptionRuntimeStore
{
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };
    private readonly string _root;

    internal LocalTranscriptionRuntimeStore(string? root = null)
    {
        _root = Path.GetFullPath(root ?? LowbeamPaths.WhisperCppDirectory);
    }

    internal string ManifestPath => Path.Combine(_root, "runtime.json");

    internal LocalTranscriptionAdmission Register(
        string engineVersion,
        string executablePath,
        string modelName,
        string modelPath)
    {
        LocalTranscriptionWorkerManifest manifest = BuildManifest(engineVersion, executablePath, modelName, modelPath);
        LocalTranscriptionAdmission admission = LocalTranscriptionWorkerValidator.Validate(manifest);
        if (!admission.Ready)
        {
            return admission;
        }

        Directory.CreateDirectory(_root);
        string temporaryPath = ManifestPath + ".tmp";
        File.WriteAllText(temporaryPath, JsonSerializer.Serialize(manifest, JsonOptions));
        File.Move(temporaryPath, ManifestPath, overwrite: true);
        return admission;
    }

    internal static LocalTranscriptionWorkerManifest BuildManifest(
        string engineVersion,
        string executablePath,
        string modelName,
        string modelPath)
    {
        string executable = Path.GetFullPath(executablePath);
        string model = Path.GetFullPath(modelPath);
        FileInfo executableFile = RequireFile(executable, "worker");
        FileInfo modelFile = RequireFile(model, "model");
        string runtimeDirectory = executableFile.DirectoryName ?? throw new InvalidDataException(
            "The transcription worker has no runtime directory.");
        LocalTranscriptionRuntimeFile[] runtimeFiles = Directory
            .EnumerateFiles(runtimeDirectory, "*.dll", SearchOption.TopDirectoryOnly)
            .OrderBy(path => path, StringComparer.OrdinalIgnoreCase)
            .Select(path =>
            {
                FileInfo file = new(path);
                return new LocalTranscriptionRuntimeFile(file.FullName, file.Length, HashFile(file.FullName));
            })
            .ToArray();
        LocalTranscriptionWorkerManifest manifest = new(
            "whisper.cpp",
            engineVersion.Trim(),
            executableFile.FullName,
            executableFile.Length,
            HashFile(executableFile.FullName),
            modelName.Trim(),
            modelFile.FullName,
            modelFile.Length,
            HashFile(modelFile.FullName),
            runtimeFiles);
        return manifest;
    }

    internal LocalTranscriptionAdmission? TryLoad()
    {
        try
        {
            if (!File.Exists(ManifestPath))
            {
                return null;
            }

            LocalTranscriptionWorkerManifest? manifest = JsonSerializer.Deserialize<LocalTranscriptionWorkerManifest>(
                File.ReadAllText(ManifestPath),
                JsonOptions);
            return manifest is null ? null : LocalTranscriptionWorkerValidator.Validate(manifest);
        }
        catch (Exception exception) when (
            exception is IOException or UnauthorizedAccessException or JsonException or ArgumentException)
        {
            return null;
        }
    }

    internal LocalTranscriptionAdmission? TryRegisterInstalledDefault()
    {
        string executablePath = Path.Combine(
            _root,
            "v1.9.5",
            "build-community",
            "bin",
            "Release",
            "whisper-cli.exe");
        // Prefer the larger model when it has been downloaded: it hears accents, music and foreign speech better.
        string largePath = Path.Combine(_root, "Models", "ggml-large-v3-turbo-q5_0.bin");
        string smallPath = Path.Combine(_root, "Models", "ggml-small.bin");
        if (!File.Exists(executablePath))
        {
            return null;
        }

        if (File.Exists(largePath))
        {
            return Register("1.9.5", executablePath, "Whisper large-v3-turbo · multilingual", largePath);
        }

        return File.Exists(smallPath)
            ? Register("1.9.5", executablePath, "Whisper small · multilingual", smallPath)
            : null;
    }

    private static FileInfo RequireFile(string path, string role)
    {
        FileInfo file = new(path);
        if (!file.Exists || file.Length <= 0)
        {
            throw new FileNotFoundException($"The local transcription {role} was not found.", path);
        }
        return file;
    }

    private static string HashFile(string path)
    {
        return HashCache.Sha256(path);
    }
}

using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using Microsoft.Win32;

namespace Lowbeam.App;

internal enum WindowsAssociationState
{
    NotRegistered,
    NeedsRepair,
    Registered
}

internal sealed record WindowsAssociationStatus(
    WindowsAssociationState State,
    string Summary,
    string ExecutablePath,
    IReadOnlyList<string> Extensions);

internal interface IFileAssociationStore
{
    string? Read(string keyPath, string valueName);

    bool KeyExists(string keyPath);

    void Write(string keyPath, string valueName, string value);

    void DeleteValue(string keyPath, string valueName);

    void DeleteTree(string keyPath);
}

internal sealed class CurrentUserFileAssociationStore : IFileAssociationStore
{
    public string? Read(string keyPath, string valueName)
    {
        using RegistryKey? key = Registry.CurrentUser.OpenSubKey(keyPath, writable: false);
        return key?.GetValue(valueName, null, RegistryValueOptions.DoNotExpandEnvironmentNames) as string;
    }

    public bool KeyExists(string keyPath)
    {
        using RegistryKey? key = Registry.CurrentUser.OpenSubKey(keyPath, writable: false);
        return key is not null;
    }

    public void Write(string keyPath, string valueName, string value)
    {
        using RegistryKey key = Registry.CurrentUser.CreateSubKey(keyPath, writable: true);
        key.SetValue(valueName, value, RegistryValueKind.String);
    }

    public void DeleteValue(string keyPath, string valueName)
    {
        using RegistryKey? key = Registry.CurrentUser.OpenSubKey(keyPath, writable: true);
        key?.DeleteValue(valueName, throwOnMissingValue: false);
    }

    public void DeleteTree(string keyPath) =>
        Registry.CurrentUser.DeleteSubKeyTree(keyPath, throwOnMissingSubKey: false);
}

internal sealed class WindowsFileAssociationService
{
    internal const string ProgId = "Lowbeam.Media";
    internal const string ApplicationRegistryName = "Lowbeam";
    internal const string ApplicationExecutableName = "Lowbeam.App.exe";
    internal const string RegisteredCapabilitiesPath = @"Software\Lowbeam\Capabilities";
    internal static readonly IReadOnlyList<string> AdmittedExtensions =
        MediaRegistry.AllSupportedExtensions.OrderBy(e => e, StringComparer.OrdinalIgnoreCase).ToArray();

    private const string ClassesRoot = @"Software\Classes";
    private const string RegisteredApplicationsPath = @"Software\RegisteredApplications";
    private const uint AssociationChangedEvent = 0x08000000;
    private const uint FlushNotification = 0x1000;

    private readonly IFileAssociationStore _store;
    private readonly Action _notifyAssociationChanged;

    internal WindowsFileAssociationService(
        IFileAssociationStore? store = null,
        Action? notifyAssociationChanged = null)
    {
        _store = store ?? new CurrentUserFileAssociationStore();
        _notifyAssociationChanged = notifyAssociationChanged ?? NotifyAssociationChanged;
    }

    internal WindowsAssociationStatus Inspect(string executablePath)
    {
        string executable = NormalizeExecutable(executablePath);
        string command = BuildOpenCommand(executable);
        string progIdRoot = $@"{ClassesRoot}\{ProgId}";
        string applicationRoot = $@"{ClassesRoot}\Applications\{ApplicationExecutableName}";
        bool anyOwnedState = _store.KeyExists(progIdRoot) ||
            _store.KeyExists(applicationRoot) ||
            _store.KeyExists(RegisteredCapabilitiesPath) ||
            _store.Read(RegisteredApplicationsPath, ApplicationRegistryName) is not null ||
            AdmittedExtensions.Any(extension =>
                _store.Read($@"{ClassesRoot}\{extension}\OpenWithProgids", ProgId) is not null ||
                _store.KeyExists($@"{ClassesRoot}\SystemFileAssociations\{extension}\shell\LowbeamOpen"));
        if (!anyOwnedState)
        {
            return new(
                WindowsAssociationState.NotRegistered,
                "Lowbeam is not registered with Windows yet. Nothing has been changed.",
                executable,
                AdmittedExtensions);
        }

        bool complete =
            _store.Read(progIdRoot, string.Empty) == "Lowbeam media" &&
            _store.Read($@"{progIdRoot}\DefaultIcon", string.Empty) == $"{executable},0" &&
            _store.Read($@"{progIdRoot}\shell\open\command", string.Empty) == command &&
            _store.Read(applicationRoot, "FriendlyAppName") == "Lowbeam" &&
            _store.Read($@"{applicationRoot}\shell\open\command", string.Empty) == command &&
            _store.Read(RegisteredApplicationsPath, ApplicationRegistryName) == RegisteredCapabilitiesPath &&
            _store.Read(RegisteredCapabilitiesPath, "ApplicationName") == "Lowbeam" &&
            _store.Read(RegisteredCapabilitiesPath, "ApplicationDescription") ==
                "Private local-first media playback" &&
            AdmittedExtensions.All(extension =>
                _store.Read($@"{applicationRoot}\SupportedTypes", extension) == string.Empty &&
                _store.Read($@"{RegisteredCapabilitiesPath}\FileAssociations", extension) == ProgId &&
                _store.Read($@"{ClassesRoot}\{extension}\OpenWithProgids", ProgId) == string.Empty &&
                _store.Read($@"{ClassesRoot}\SystemFileAssociations\{extension}\shell\LowbeamOpen", string.Empty) == "Open with Lowbeam" &&
                _store.Read($@"{ClassesRoot}\SystemFileAssociations\{extension}\shell\LowbeamOpen", "MultiSelectModel") == "Player" &&
                _store.Read($@"{ClassesRoot}\SystemFileAssociations\{extension}\shell\LowbeamOpen\command", string.Empty) == command);

        return complete
            ? new(
                WindowsAssociationState.Registered,
                "Lowbeam is available in Open with for the admitted media type. Windows still owns your default choice.",
                executable,
                AdmittedExtensions)
            : new(
                WindowsAssociationState.NeedsRepair,
                "Lowbeam's per-user Open with registration is incomplete or points to another build.",
                executable,
                AdmittedExtensions);
    }

    internal WindowsAssociationStatus Register(string executablePath)
    {
        string executable = NormalizeExecutable(executablePath);
        string command = BuildOpenCommand(executable);
        string progIdRoot = $@"{ClassesRoot}\{ProgId}";
        string applicationRoot = $@"{ClassesRoot}\Applications\{ApplicationExecutableName}";

        _store.Write(progIdRoot, string.Empty, "Lowbeam media");
        _store.Write($@"{progIdRoot}\DefaultIcon", string.Empty, $"{executable},0");
        _store.Write($@"{progIdRoot}\shell\open\command", string.Empty, command);
        _store.Write(applicationRoot, "FriendlyAppName", "Lowbeam");
        _store.Write($@"{applicationRoot}\shell\open\command", string.Empty, command);
        _store.Write(RegisteredCapabilitiesPath, "ApplicationName", "Lowbeam");
        _store.Write(
            RegisteredCapabilitiesPath,
            "ApplicationDescription",
            "Private local-first media playback");
        _store.Write(RegisteredApplicationsPath, ApplicationRegistryName, RegisteredCapabilitiesPath);
        foreach (string extension in AdmittedExtensions)
        {
            _store.Write($@"{applicationRoot}\SupportedTypes", extension, string.Empty);
            _store.Write($@"{RegisteredCapabilitiesPath}\FileAssociations", extension, ProgId);
            _store.Write($@"{ClassesRoot}\{extension}\OpenWithProgids", ProgId, string.Empty);
            string assocShellRoot = $@"{ClassesRoot}\SystemFileAssociations\{extension}\shell\LowbeamOpen";
            _store.Write(assocShellRoot, string.Empty, "Open with Lowbeam");
            _store.Write(assocShellRoot, "Icon", $"{executable},0");
            _store.Write(assocShellRoot, "MultiSelectModel", "Player");
            _store.Write($@"{assocShellRoot}\command", string.Empty, command);
        }
        _notifyAssociationChanged();

        WindowsAssociationStatus status = Inspect(executable);
        if (status.State != WindowsAssociationState.Registered)
        {
            throw new InvalidOperationException("Windows did not retain Lowbeam's complete per-user registration.");
        }
        return status;
    }

    internal WindowsAssociationStatus Unregister(string executablePath)
    {
        string executable = NormalizeExecutable(executablePath);
        _store.DeleteTree($@"{ClassesRoot}\{ProgId}");
        _store.DeleteTree($@"{ClassesRoot}\Applications\{ApplicationExecutableName}");
        _store.DeleteTree(RegisteredCapabilitiesPath);
        _store.DeleteValue(RegisteredApplicationsPath, ApplicationRegistryName);
        foreach (string extension in AdmittedExtensions)
        {
            _store.DeleteValue($@"{ClassesRoot}\{extension}\OpenWithProgids", ProgId);
            _store.DeleteTree($@"{ClassesRoot}\SystemFileAssociations\{extension}\shell\LowbeamOpen");
        }
        _notifyAssociationChanged();
        return Inspect(executable);
    }

    internal static string BuildOpenCommand(string executablePath) =>
        $"\"{NormalizeExecutable(executablePath)}\" --open-media \"%1\"";

    private static string NormalizeExecutable(string executablePath)
    {
        string fullPath = Path.GetFullPath(executablePath);
        FileInfo executable = new(fullPath);
        if (!executable.Exists || executable.Length <= 0 ||
            !executable.Name.Equals(ApplicationExecutableName, StringComparison.OrdinalIgnoreCase))
        {
            throw new FileNotFoundException("The verified Lowbeam application executable was not found.", fullPath);
        }
        return fullPath;
    }

    private static void NotifyAssociationChanged()
    {
        try
        {
            SHChangeNotify(AssociationChangedEvent, FlushNotification, nint.Zero, nint.Zero);
        }
        catch (Exception exception) when (exception is DllNotFoundException or EntryPointNotFoundException)
        {
            throw new Win32Exception("Windows could not refresh file-association state.", exception);
        }
    }

    [DllImport("shell32.dll")]
    private static extern void SHChangeNotify(
        uint eventId,
        uint flags,
        nint item1,
        nint item2);
}

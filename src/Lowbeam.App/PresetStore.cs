using System.IO;
using System.Text.Json;

namespace Lowbeam.App;

internal sealed record SavedLookPreset(
    string Name,
    PictureLook Look,
    string? LutPath = null,
    double LutStrength = 100.0,
    bool IsBuiltIn = false);

internal sealed record SavedAudioPreset(
    string Name,
    bool VoiceBoost,
    double VoiceAmount,
    bool NightMode,
    bool NoiseReduction,
    bool AutoLevel,
    string StemEngine,
    bool IsBuiltIn = false);

internal sealed record PresetStoreData(
    List<SavedLookPreset> LookPresets,
    List<SavedAudioPreset> AudioPresets);

internal sealed class PresetStore
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true
    };

    private static readonly IReadOnlyList<SavedLookPreset> BuiltInLooks =
    [
        new("Neutral (Reset)", PictureLook.Neutral, null, 100, IsBuiltIn: true),
        new("Dark Room Cinema", new PictureLook(Shadows: 22, Brightness: 0, Contrast: 8, Colour: 4, Banding: 30, Grain: 0, Sharp: 12, Clarity: 14, Temp: 6, Tint: 0, Hue: 0), null, 100, IsBuiltIn: true),
        new("Fix Dim Phone Video", new PictureLook(Shadows: 36, Brightness: 8, Contrast: 12, Colour: 8, Banding: 25, Grain: 18, Sharp: 22, Clarity: 18, Temp: 4, Tint: 0, Hue: 0), null, 100, IsBuiltIn: true),
        new("Cool Green / Pink Cast", new PictureLook(Shadows: 10, Brightness: 0, Contrast: 6, Colour: 0, Banding: 0, Grain: 0, Sharp: 10, Clarity: 10, Temp: -12, Tint: -18, Hue: 0), null, 100, IsBuiltIn: true)
    ];

    private static readonly IReadOnlyList<SavedAudioPreset> BuiltInAudio =
    [
        new("Natural (Off)", false, 100, false, false, false, "bandit_v2", IsBuiltIn: true),
        new("Late-Night Dialogue", true, 85, true, false, true, "bandit_v2", IsBuiltIn: true),
        new("Podcast / Interview Clean", true, 100, false, true, true, "bandit_v2", IsBuiltIn: true),
        new("Loud Music Killer", true, 90, false, false, true, "bandit_roformer_unison", IsBuiltIn: true)
    ];

    private readonly string _path;
    private PresetStoreData _data;

    internal PresetStore(string? customPath = null)
    {
        _path = customPath ?? Path.Combine(LowbeamPaths.AppDataRoot, "presets.json");
        _data = LoadCore();
    }

    internal IReadOnlyList<SavedLookPreset> GetLookPresets()
    {
        List<SavedLookPreset> all = [.. BuiltInLooks];
        all.AddRange(_data.LookPresets.Where(p => !p.IsBuiltIn));
        return all;
    }

    internal IReadOnlyList<SavedAudioPreset> GetAudioPresets()
    {
        List<SavedAudioPreset> all = [.. BuiltInAudio];
        all.AddRange(_data.AudioPresets.Where(p => !p.IsBuiltIn));
        return all;
    }

    internal void SaveLookPreset(SavedLookPreset preset)
    {
        string cleanName = (preset.Name ?? string.Empty).Trim();
        if (cleanName.Length == 0) return;
        _data.LookPresets.RemoveAll(p => string.Equals(p.Name, cleanName, StringComparison.OrdinalIgnoreCase));
        _data.LookPresets.Add(preset with { Name = cleanName, IsBuiltIn = false });
        SaveCore();
    }

    internal bool DeleteLookPreset(string name)
    {
        int removed = _data.LookPresets.RemoveAll(p => string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase));
        if (removed > 0) SaveCore();
        return removed > 0;
    }

    internal void SaveAudioPreset(SavedAudioPreset preset)
    {
        string cleanName = (preset.Name ?? string.Empty).Trim();
        if (cleanName.Length == 0) return;
        _data.AudioPresets.RemoveAll(p => string.Equals(p.Name, cleanName, StringComparison.OrdinalIgnoreCase));
        _data.AudioPresets.Add(preset with { Name = cleanName, IsBuiltIn = false });
        SaveCore();
    }

    internal bool DeleteAudioPreset(string name)
    {
        int removed = _data.AudioPresets.RemoveAll(p => string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase));
        if (removed > 0) SaveCore();
        return removed > 0;
    }

    private PresetStoreData LoadCore()
    {
        try
        {
            if (File.Exists(_path))
            {
                PresetStoreData? parsed = JsonSerializer.Deserialize<PresetStoreData>(File.ReadAllText(_path), JsonOptions);
                if (parsed is not null)
                {
                    return new PresetStoreData(parsed.LookPresets ?? [], parsed.AudioPresets ?? []);
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
        }
        return new PresetStoreData([], []);
    }

    private void SaveCore()
    {
        try
        {
            string? dir = Path.GetDirectoryName(_path);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            DurableFile.WriteAllTextAtomic(_path, JsonSerializer.Serialize(_data, JsonOptions));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }
}

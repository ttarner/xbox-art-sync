using System.Text.Json;
using XboxArtSync.Core;

namespace XboxArtSync.Infrastructure;

public static class AppPaths
{
    public static string LocalRoot => Environment.GetEnvironmentVariable("XBOXARTSYNC_DATA_ROOT") is { Length: > 0 } root
        ? Path.Combine(root, "local") : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "XboxArtSync");
    public static string RoamingRoot => Environment.GetEnvironmentVariable("XBOXARTSYNC_DATA_ROOT") is { Length: > 0 } root
        ? Path.Combine(root, "roaming") : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "XboxArtSync");
    public static string DefaultLibrariesDirectory => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "Packages", "Microsoft.GamingApp_8wekyb3d8bbwe", "LocalState", "ThirdPartyLibraries");
    public static string MetadataCache => Path.Combine(LocalRoot, "cache");
    public static string Backups => Path.Combine(LocalRoot, "backups");
    public static string Manifests => Path.Combine(LocalRoot, "manifests");
    public static string State => Path.Combine(LocalRoot, "state");
}

public sealed class ConfigurationService : IConfigurationService
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        AllowTrailingCommas = true,
        ReadCommentHandling = JsonCommentHandling.Skip
    };
    public string ConfigurationPath => Path.Combine(AppPaths.RoamingRoot, "config.json");

    public async Task<ToolConfiguration> LoadAsync(CancellationToken cancellationToken)
    {
        if (!File.Exists(ConfigurationPath)) return new();
        try
        {
            await using var stream = File.OpenRead(ConfigurationPath);
            var value = await JsonSerializer.DeserializeAsync<ToolConfiguration>(stream, JsonOptions, cancellationToken) ??
                throw new InvalidDataException($"Configuration file is empty: {ConfigurationPath}");
            value = value with { ArtworkProfile = ArtworkProfileSettings.Infer(value) };
            Validate(value);
            return value;
        }
        catch (JsonException ex)
        {
            throw new InvalidDataException(
                $"Configuration contains invalid JSON at line {(ex.LineNumber ?? 0) + 1}, byte {(ex.BytePositionInLine ?? 0) + 1}: {ConfigurationPath}. " +
                "Fix the JSON or rename the file and run 'config init'.", ex);
        }
    }

    public async Task SaveAsync(ToolConfiguration configuration, CancellationToken cancellationToken)
    {
        configuration = configuration with { ArtworkProfile = ArtworkProfileSettings.Infer(configuration) };
        Validate(configuration);
        Directory.CreateDirectory(Path.GetDirectoryName(ConfigurationPath)!);
        var temp = ConfigurationPath + ".tmp";
        await using (var stream = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None, 4096, true))
            await JsonSerializer.SerializeAsync(stream, configuration, JsonOptions, cancellationToken);
        File.Move(temp, ConfigurationPath, true);
    }

    public static void Validate(ToolConfiguration c)
    {
        if (c.SchemaVersion != 1) throw new InvalidDataException($"Unsupported configuration schema {c.SchemaVersion}.");
        if (c.TargetWidth <= 0 || c.TargetHeight <= 0 || c.MinimumWidth <= 0 || c.MinimumHeight <= 0)
            throw new InvalidDataException("Image dimensions must be positive.");
        if (c.MaxConcurrency is < 1 or > 32) throw new InvalidDataException("maxConcurrency must be between 1 and 32.");
        if (c.HttpTimeoutSeconds is < 5 or > 300) throw new InvalidDataException("httpTimeoutSeconds must be between 5 and 300.");
        if (c.MaximumDownloadBytes is < 1024 or > 100 * 1024 * 1024) throw new InvalidDataException("maximumDownloadBytes is outside the safe range.");
        if (string.IsNullOrWhiteSpace(c.PreferredLanguage)) throw new InvalidDataException("preferredLanguage is required.");
    }
}

public static class Hashing
{
    public static async Task<string> Sha256Async(string path, CancellationToken cancellationToken)
    {
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, true);
        var hash = await System.Security.Cryptography.SHA256.HashDataAsync(stream, cancellationToken);
        return Convert.ToHexString(hash).ToLowerInvariant();
    }
}

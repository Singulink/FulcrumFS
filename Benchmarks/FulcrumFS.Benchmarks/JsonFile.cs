using System.Text.Json;

namespace FulcrumFS.Benchmarks;

internal static class JsonFile
{
    private static readonly JsonSerializerOptions _options = new() { WriteIndented = true };

    public static void Write<T>(string path, T value) => File.WriteAllBytes(path, JsonSerializer.SerializeToUtf8Bytes(value, _options));

    public static T Read<T>(string path) =>
        JsonSerializer.Deserialize<T>(File.ReadAllBytes(path), _options) ?? throw new InvalidDataException($"'{path}' holds no value.");
}

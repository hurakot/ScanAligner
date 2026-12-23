using System.Text.Json;
using System.Text.Json.Serialization;

namespace ScanAligner.Core;

public sealed record ProjectState(int Version, string ImageName, int Width, int Height,
    ProcessingSettings Settings);

public static class StateStore
{
    private static readonly JsonSerializerOptions Options = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() }
    };

    public static string PathFor(ImageDocument doc) => doc.FilePath + ".json";

    public static void Save(ImageDocument doc, ProcessingSettings settings)
    {
        settings.Validate();
        var state = new ProjectState(4, Path.GetFileName(doc.FilePath), doc.Width, doc.Height,
            settings with { TextQuarterTurns = settings.TextQuarterTurns ?? 0 });
        string path = PathFor(doc), temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllText(temp, JsonSerializer.Serialize(state, Options));
            File.Move(temp, path, overwrite: true);
        }
        finally { if (File.Exists(temp)) File.Delete(temp); }
    }

    public static ProcessingSettings Load(ImageDocument doc)
    {
        var state = JsonSerializer.Deserialize<ProjectState>(File.ReadAllText(PathFor(doc)), Options)
            ?? throw new InvalidDataException("Пустое состояние.");
        if (state.Version is not (1 or 2 or 3 or 4) || state.ImageName != Path.GetFileName(doc.FilePath) ||
            state.Width != doc.Width || state.Height != doc.Height || state.Settings is null)
            throw new InvalidDataException("JSON относится к другому изображению или версии.");
        state.Settings.Validate();
        // В v1/v2 положительный Y означал движение вниз. Сохраняем геометрию.
        var settings = state.Version < 3
            ? state.Settings with { OffsetY = -state.Settings.OffsetY }
            : state.Settings;
        return settings with { TextQuarterTurns = state.Version < 4 ? 0 : settings.TextQuarterTurns ?? 0 };
    }
}

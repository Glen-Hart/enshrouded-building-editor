using Kiln;

namespace EnshroudedBuildingEditor;

public sealed partial class BuildingEditorMod
{
    private const string EditorLanguageKey = "editorLanguage";
    private int editorLanguage;

    private const int LastLanguageOption = 15;
    private static readonly (string Tag, string Name)[] Languages =
    [
        ("en", "English"),
        ("de", "Deutsch"),
        ("fr", "French"),
        ("it", "Italian"),
        ("es", "Spanish"),
        ("ru", "Russian"),
        ("pl", "Polish"),
        ("ja", "Japanese"),
        ("ko", "Korean"),
        ("pt-BR", "Brazilian Portuguese"),
        ("th", "Thai"),
        ("tr", "Turkish"),
        ("zh-CN", "Simplified Chinese"),
        ("zh-TW", "Traditional Chinese"),
        ("uk", "Ukrainian")
    ];

    private string L(string key, params object[] args)
    {
        int selected = Volatile.Read(ref editorLanguage);
        if (selected > 0 && selected <= Languages.Length)
            return Context.Locale.GetIn(Languages[selected - 1].Tag, key, args);

        return Text(key, args);
    }

    private string[] LanguageOptions() =>
        [L("follow_game"), .. Languages.Select(language => language.Name)];

    private string[] ScopeLabels() =>
        [L("camera_area"), L("current_flame_altar"), L("all_adjoining_flame_altars")];

    private string MaterialLabel(MaterialChoice choice)
    {
        if (choice.Id == 0)
            return L("choose_a_material");

        string name = choice.DisplayName ?? choice.Label;
        if (choice.UsesFallbackName)
            name = L("material_" + choice.Id) + "*";
        else if (choice.Id == PinkShroudSlimeId)
            name = L("pink_shroud_slime");
        else if (name == "Unnamed material")
            name = L("unnamed_material");
        else if (choice.IsDrop)
            name = L("drops_material", name[6..]);

        string kind = L(choice.Kind?.ToLowerInvariant() ?? "material");
        return $"{kind} · {name}";
    }

    private string ProgressUnit(string unit) => unit switch
    {
        "batches" => L("batches"),
        "cached batches" => L("cached_batches"),
        "samples" => L("samples"),
        "surface cells" => L("surface_cells"),
        _ => unit
    };

    private string EffectLabel(string effect) => effect switch
    {
        "Decay" => L("decay"),
        "Ivy" => L("ivy"),
        "Mycelium" => L("mycelium"),
        "Climbing Rose" => L("climbing_rose"),
        "Wisteria" => L("wisteria"),
        "Underwater Overgrowth" => L("underwater_overgrowth"),
        "Overgrowth" => L("overgrowth"),
        _ => effect
    };
}

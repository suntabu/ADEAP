using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using Avalonia;

namespace AdeapEditor.Desktop;

internal static class L10n
{
    private const string Prefix = "Localization.Adeap.";
    private static readonly Lazy<IReadOnlyDictionary<string, string>> Chinese = new(() => Read("zh-CN"));
    private static readonly Lazy<IReadOnlyDictionary<string, string>> English = new(() => Read("en-US"));

    internal static string Language { get; private set; } =
        CultureInfo.CurrentUICulture.TwoLetterISOLanguageName == "zh" ? "zh-CN" : "en-US";

    internal static IReadOnlyDictionary<string, string> Load(string language) =>
        language == "zh-CN" ? Chinese.Value : English.Value;

    internal static string T(string key) => Load(Language).TryGetValue(key, out string? value) ? value : key;

    internal static void Apply(Application application, string language)
    {
        Language = language == "zh-CN" ? "zh-CN" : "en-US";
        foreach ((string key, string value) in Load(Language))
            application.Resources[key] = value;
    }

    private static IReadOnlyDictionary<string, string> Read(string language)
    {
        string name = $"AdeapEditor.Desktop.I18n.{language}.json";
        using Stream stream = typeof(L10n).Assembly.GetManifestResourceStream(name)
            ?? throw new InvalidOperationException(name);
        using JsonDocument document = JsonDocument.Parse(stream);
        return document.RootElement.EnumerateObject().ToDictionary(property => Prefix + property.Name,
            property => property.Value.GetString()!);
    }
}

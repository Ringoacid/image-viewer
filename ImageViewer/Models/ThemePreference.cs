using System.Text.Json.Serialization;

namespace ImageViewer.Models;

[JsonConverter(typeof(JsonStringEnumConverter<ThemePreference>))]
public enum ThemePreference
{
    System,
    Light,
    Dark,
}

using System.Collections.Generic;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace MusicPlayer.Services.Wallpaper
{
    /// <summary>壁纸包 manifest.json。options 用于声明可自定义项，由宿主渲染成设置控件。</summary>
    internal sealed class WallpaperManifest
    {
        [JsonPropertyName("name")] public string? Name { get; set; }
        [JsonPropertyName("version")] public string? Version { get; set; }
        [JsonPropertyName("author")] public string? Author { get; set; }
        [JsonPropertyName("options")] public List<WallpaperOption>? Options { get; set; }
    }

    internal sealed class WallpaperOption
    {
        [JsonPropertyName("id")] public string? Id { get; set; }
        /// <summary>bool | range | image | color | text</summary>
        [JsonPropertyName("type")] public string? Type { get; set; }
        [JsonPropertyName("label")] public string? Label { get; set; }
        [JsonPropertyName("default")] public JsonElement Default { get; set; }
        [JsonPropertyName("min")] public double? Min { get; set; }
        [JsonPropertyName("max")] public double? Max { get; set; }
    }

    /// <summary>C# → 页面 的消息体。type 决定页面如何处理。</summary>
    internal sealed class WallpaperMessage
    {
        [JsonPropertyName("type")] public string Type { get; set; } = "";
        [JsonPropertyName("title")] public string? Title { get; set; }
        [JsonPropertyName("artist")] public string? Artist { get; set; }
        [JsonPropertyName("lyric")] public string? Lyric { get; set; }
        [JsonPropertyName("cover")] public string? Cover { get; set; }
        [JsonPropertyName("color")] public string? Color { get; set; }
        [JsonPropertyName("accent")] public string? Accent { get; set; }
        [JsonPropertyName("playing")] public bool? Playing { get; set; }
        [JsonPropertyName("options")] public Dictionary<string, JsonElement>? Options { get; set; }
        [JsonPropertyName("values")] public double[]? Values { get; set; }
    }
}

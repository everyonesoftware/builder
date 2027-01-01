using Builder.Extensions.Api;

namespace Builder.Extensions.CSharp;

internal static class CSharpArtwork
{
    // The extension's own tile: "C#" on purple.
    internal static readonly ExtensionIcon Extension = new(
    [
        new(IconShape.RoundedRectangle(0, 0, 48, 48, 11), Fill: "#3B285D"),
        new("M24,16 A9,9 0 1 0 24,32", Stroke: "#F1E6FF", StrokeWidth: 3.6),
        new("M32,17 L29,31 M38,17 L35,31 M28,22 H39 M27,27 H38", Stroke: "#F1E6FF",
            StrokeWidth: 2.2),
    ]);

    // Seti UI C# artwork, drawn for a project card. See ProjectIcons.LICENSE.txt.
    private const string Letter =
        "M7.1 15.9c0-1.3.2-2.4.6-3.4.4-1 .9-1.8 1.6-2.5.7-.7 1.5-1.2 2.4-1.6s1.9-.5 2.9-.5 1.9.2 2.7.6c.8.4 1.5.9 2 1.4l-2.2 2.5c-.4-.3-.7-.6-1.1-.7-.4-.1-.8-.3-1.4-.3-.5 0-.9.1-1.3.3-.4.2-.8.5-1.1.9s-.5.8-.7 1.4c-.2.6-.3 1.2-.3 1.9 0 1.5.3 2.6 1 3.3.7.8 1.5 1.2 2.6 1.2.5 0 1-.1 1.4-.3.4-.2.8-.5 1.1-.9l2.2 2.5c-.7.8-1.4 1.3-2.2 1.7-.8.4-1.7.6-2.7.6s-2-.2-2.9-.5-1.7-.8-2.4-1.5-1.1-1.7-1.5-2.7c-.5-.9-.7-2.1-.7-3.4z";
    private const string Hash =
        "M21.8 17.1h-1l-.4 2.4h-1.2l.4-2.4h-1.2V16h1.5l.2-1.6h-1.3v-1.1h1.5l.4-2.4h1.2l-.4 2.4h1l.4-2.4h1.2l-.4 2.4H25v1.1h-1.6l-.2 1.6h1.3v1.1h-1.6l-.4 2.4h-1.2c0 .1.5-2.4.5-2.4zm-.8-1h1l.2-1.6h-1l-.2 1.6z";

    internal static readonly ExtensionIcon Project = new(
        [new(Letter, Fill: "#498BA7"), new(Hash, Fill: "#498BA7")],
        Frame: new(5, 5, 22));
}

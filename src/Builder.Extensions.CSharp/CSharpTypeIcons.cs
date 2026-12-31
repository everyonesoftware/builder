using Builder.Extensions.Api;

namespace Builder.Extensions.CSharp;

// A letter on a colored tile for each kind of type, legible at the size of a line of text.
internal static class CSharpTypeIcons
{
    private const string Class =
        "M31,17 C29,14.5 27,13.5 24,13.5 C18.5,13.5 15.5,18 15.5,24 " +
        "C15.5,30 18.5,34.5 24,34.5 C27,34.5 29,33.5 31,31";
    private const string Struct =
        "M30,17 C28.5,14.8 26.5,14 24,14 C20.5,14 18,16 18,19 C18,25.5 30,22.5 30,29 " +
        "C30,32 27.5,34 24,34 C21,34 19,33 17.5,30.5";
    private const string Record =
        "M18,34 V14 H25 C29,14 31,16.5 31,19.5 C31,22.5 29,25 25,25 H18 M25,25 L31,34";
    private const string Interface = "M18,14 H30 M24,14 V34 M18,34 H30";
    private const string Enum = "M30,14 H18 V34 H30 M18,24 H28";
    private const string Delegate = "M18,14 V34 H23 C29,34 32,30 32,24 C32,18 29,14 23,14 Z";

    // Keyed by the kind the code structure gives each type.
    internal static readonly IReadOnlyDictionary<string, ExtensionIcon> ByKind =
        new Dictionary<string, ExtensionIcon>(StringComparer.Ordinal)
        {
            ["Class"] = Tile("#B5651D", Class),
            ["Struct"] = Tile("#7B55B5", Struct),
            ["Record"] = Tile("#16807A", Record),
            ["Record struct"] = Tile("#7B55B5", Record),
            ["Interface"] = Tile("#2F6FB8", Interface),
            ["Enum"] = Tile("#4C8538", Enum),
            ["Delegate"] = Tile("#B0445A", Delegate),
        };

    private static ExtensionIcon Tile(string color, string letter) => new(
    [
        new(IconShape.RoundedRectangle(4, 4, 40, 40, 9), Fill: color),
        new(letter, Stroke: "#FFFFFF", StrokeWidth: 4.5),
    ]);
}

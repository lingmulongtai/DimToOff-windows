using System.Globalization;

namespace DimToOff.Localization;

/// <summary>
/// Picks English or Simplified Chinese text for the user-visible strings of the tray process.
/// </summary>
internal static class Loc
{
    public static bool IsChinese { get; } = IsSimplifiedChinese(CultureInfo.CurrentUICulture);

    public static string T(string english, string chinese) => IsChinese ? chinese : english;

    public static string F(string englishFormat, string chineseFormat, params object[] args) =>
        string.Format(IsChinese ? chineseFormat : englishFormat, args);

    private static bool IsSimplifiedChinese(CultureInfo culture) =>
        culture.Name.StartsWith("zh-CN", StringComparison.OrdinalIgnoreCase) ||
        culture.Name.StartsWith("zh-SG", StringComparison.OrdinalIgnoreCase) ||
        culture.Name.StartsWith("zh-Hans", StringComparison.OrdinalIgnoreCase);
}

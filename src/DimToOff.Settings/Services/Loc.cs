using System.Globalization;

namespace DimToOff.Settings.Services;

/// <summary>
/// Picks English or Simplified Chinese text for strings that are formatted in code.
/// Static XAML text is localized separately with x:Uid and the .resw resource files.
/// </summary>
internal static class Loc
{
    public static bool IsChinese { get; } = IsSimplifiedChinese(CultureInfo.CurrentUICulture);

    public static string SentenceSeparator => IsChinese ? string.Empty : " ";

    public static string T(string english, string chinese) => IsChinese ? chinese : english;

    public static string F(string englishFormat, string chineseFormat, params object[] args) =>
        string.Format(IsChinese ? chineseFormat : englishFormat, args);

    private static bool IsSimplifiedChinese(CultureInfo culture) =>
        culture.Name.StartsWith("zh-CN", StringComparison.OrdinalIgnoreCase) ||
        culture.Name.StartsWith("zh-SG", StringComparison.OrdinalIgnoreCase) ||
        culture.Name.StartsWith("zh-Hans", StringComparison.OrdinalIgnoreCase);
}

using System.Text.RegularExpressions;
using Jellyfin.Plugin.WatchOrder.WebClient;
using Xunit;

namespace Jellyfin.Plugin.WatchOrder.Tests;

/// <summary>
/// Checks the translations in client.js: each language has exactly the texts the page uses, with the same placeholders.
/// </summary>
public partial class ClientTextTests
{
    private static readonly string _client = ReadClient();

    private static readonly HashSet<string> _used = [.. UsedText().Matches(_client).Select(m => m.Groups[1].Value)];

    public static TheoryData<string> Languages => [.. Tables().Keys];

    [Fact]
    public void French_IsATranslation() => Assert.Contains("fr", Tables().Keys);

    [Theory]
    [MemberData(nameof(Languages))]
    public void Translation_HasEveryTextThePageUses(string language)
        => Assert.Empty(_used.Except(Tables()[language].Keys));

    [Theory]
    [MemberData(nameof(Languages))]
    public void Translation_HasNoTextThePageNoLongerUses(string language)
        => Assert.Empty(Tables()[language].Keys.Except(_used));

    [Theory]
    [MemberData(nameof(Languages))]
    public void Translation_KeepsThePlaceholders(string language)
        => Assert.All(Tables()[language], text => Assert.Equal(Placeholders(text.Key), Placeholders(text.Value)));

    private static string[] Placeholders(string text)
        => [.. Placeholder().Matches(text).Select(m => m.Value).Distinct().Order(StringComparer.Ordinal)];

    private static Dictionary<string, Dictionary<string, string>> Tables()
    {
        var block = TextsBlock().Match(_client);
        Assert.True(block.Success, "TEXTS wasn't found in client.js");
        return Language().Matches(block.Groups[1].Value).ToDictionary(
            language => language.Groups[1].Value,
            language => Entry().Matches(language.Groups[2].Value).ToDictionary(e => e.Groups[1].Value, e => e.Groups[2].Value));
    }

    private static string ReadClient()
    {
        var assembly = typeof(ScriptInjector).Assembly;
        var name = Assert.Single(assembly.GetManifestResourceNames(), n => n.EndsWith("client.js", StringComparison.Ordinal));
        using var reader = new StreamReader(assembly.GetManifestResourceStream(name)!);
        return reader.ReadToEnd().ReplaceLineEndings("\n");
    }

    [GeneratedRegex(@"\btr\('((?:[^'\\]|\\.)*)'")]
    private static partial Regex UsedText();

    [GeneratedRegex(@"\{\d\}")]
    private static partial Regex Placeholder();

    [GeneratedRegex(@"const TEXTS = \{\n(.*?)\n    \};", RegexOptions.Singleline)]
    private static partial Regex TextsBlock();

    [GeneratedRegex(@"^        ([a-z]{2}): \{\n(.*?)\n        \}", RegexOptions.Singleline | RegexOptions.Multiline)]
    private static partial Regex Language();

    [GeneratedRegex(@"^            '((?:[^'\\]|\\.)*)': '((?:[^'\\]|\\.)*)',?$", RegexOptions.Multiline)]
    private static partial Regex Entry();
}

using DeskSphere.Core.Localization;
using Xunit;

namespace DeskSphere.Core.Tests;

public sealed class AppCultureTests
{
    [Theory]
    [InlineData("fr", "fr")]
    [InlineData("fr-FR", "fr")]
    [InlineData("FR", "fr")]
    [InlineData("en", "en")]
    [InlineData("en-US", "en")]
    [InlineData("es-ES", "es")]
    [InlineData("zh-CN", "zh-Hans")]
    [InlineData("zh-Hans", "zh-Hans")]
    [InlineData("zh-TW", "zh-Hans")] // tout chinois retombe sur le satellite simplifié fourni
    [InlineData("zh_Hans", "zh-Hans")] // tiret bas toléré (forme POSIX)
    [InlineData("ar-EG", "ar")]
    [InlineData("de-DE", null)] // langue non prise en charge
    [InlineData("", null)]
    [InlineData("   ", null)]
    [InlineData(null, null)]
    public void Normalize_MapsToSupportedCode(string? input, string? expected)
        => Assert.Equal(expected, AppCulture.Normalize(input));

    [Fact]
    public void Resolve_StoredPreferenceWinsOverConfiguredAndSystem()
        => Assert.Equal("es", AppCulture.Resolve("es-ES", "fr", "en-US"));

    [Fact]
    public void Resolve_ConfiguredWinsOverSystemWhenNoStoredPreference()
        => Assert.Equal("zh-Hans", AppCulture.Resolve(null, "zh-CN", "fr-FR"));

    [Fact]
    public void Resolve_UnsupportedStoredFallsThroughToConfigured()
        => Assert.Equal("ar", AppCulture.Resolve("de-DE", "ar-EG", "fr"));

    [Fact]
    public void Resolve_SystemCultureWhenNothingConfigured()
        => Assert.Equal("fr", AppCulture.Resolve("", "", "fr-FR"));

    [Fact]
    public void Resolve_FallsBackToEnglishWhenNothingUsable()
        => Assert.Equal("en", AppCulture.Resolve(null, "", "de-DE"));

    [Theory]
    [InlineData("ar", true)]
    [InlineData("ar-EG", true)]
    [InlineData("fr", false)]
    [InlineData("zh-Hans", false)]
    [InlineData(null, false)]
    public void IsRightToLeft_OnlyForArabic(string? code, bool expected)
        => Assert.Equal(expected, AppCulture.IsRightToLeft(code));

    [Fact]
    public void Supported_ListsTheFiveLanguagesInSelectorOrder()
        => Assert.Equal(
            ["fr", "en", "es", "zh-Hans", "ar"],
            AppCulture.Supported.Select(s => s.Code).ToArray());
}

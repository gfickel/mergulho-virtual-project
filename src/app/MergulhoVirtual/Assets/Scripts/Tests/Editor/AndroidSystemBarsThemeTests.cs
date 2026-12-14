#if UNITY_ANDROID
using System.IO;
using NUnit.Framework;

/// <summary>
/// The build step that colours Android's system bars reads the bar colour out of
/// the design-token sheet. If that read ever stops matching — the token renamed,
/// the generator switching notation — the build does not fail, it quietly falls
/// back to a constant, and the system strip stops following the app's bottom bar.
/// These tests are what would notice.
/// </summary>
public class AndroidSystemBarsThemeTests
{
    [Test]
    public void TheShippedTokenSheet_YieldsTheBarColour()
    {
        string uss = File.ReadAllText("Assets/DesignSystem/Tokens/_colors-light.uss");

        Assert.IsTrue(AndroidSystemBarsTheme.TryParseToken(uss, out string color),
            "--md-sys-color-inverse-surface must be readable as #RRGGBB, or the theme falls back to a constant");
        StringAssert.IsMatch("^#[0-9A-F]{6}$", color);
    }

    [Test]
    public void TryParseToken_ReadsTheSixDigitForm_AndNormalisesCase()
    {
        Assert.IsTrue(AndroidSystemBarsTheme.TryParseToken(
            ":root {\n    --md-sys-color-inverse-surface:  #050b14 ;\n}", out string color));
        Assert.AreEqual("#050B14", color);
    }

    [Test]
    public void TryParseToken_DoesNotMatchANeighbouringToken()
    {
        // inverse-surface-tint must not be mistaken for inverse-surface.
        Assert.IsFalse(AndroidSystemBarsTheme.TryParseToken(
            "--md-sys-color-inverse-surface-tint: #FFFFFF;", out _));
    }

    [Test]
    public void TryParseToken_RejectsAnythingButSixHexDigits()
    {
        // USS writes alpha last (#RRGGBBAA), Android first (#AARRGGBB): passing an
        // eight-digit value through would be a different colour, not an error.
        Assert.IsFalse(AndroidSystemBarsTheme.TryParseToken("--md-sys-color-inverse-surface: #050B14FF;", out _));
        Assert.IsFalse(AndroidSystemBarsTheme.TryParseToken("--md-sys-color-inverse-surface: rgb(5, 11, 20);", out _));
        Assert.IsFalse(AndroidSystemBarsTheme.TryParseToken("", out _));
        Assert.IsFalse(AndroidSystemBarsTheme.TryParseToken(null, out _));
    }

    [Test]
    public void BuildXml_DefinesTheStyleTheManifestNames()
    {
        string xml = AndroidSystemBarsTheme.BuildXml("#050B14");

        StringAssert.Contains("<style name=\"MergulhoVirtualTheme\" parent=\"BaseUnityGameActivityTheme\">", xml);
        StringAssert.Contains("<color name=\"mv_system_bar\">#050B14</color>", xml);

        string manifest = File.ReadAllText("Assets/Plugins/Android/AndroidManifest.xml");
        StringAssert.Contains("android:theme=\"@style/" + AndroidSystemBarsTheme.StyleName + "\"", manifest,
            "the manifest and the generated style must agree on the name");
    }
}
#endif

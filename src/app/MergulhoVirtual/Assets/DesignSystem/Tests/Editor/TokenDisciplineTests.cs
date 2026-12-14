using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using NUnit.Framework;
using UnityEngine;

namespace MergulhoVirtual.DesignSystem.Tests
{
    /// <summary>
    /// Enforces the design-system contract at the stylesheet level, so the
    /// designer can re-theme by touching tokens only:
    ///  - light and dark themes define the exact same variable set,
    ///  - every var(--md-*) used by a component resolves to a defined token,
    ///  - no hard-coded colors in component USS (rgba(0,0,0,0) is the one
    ///    allowed literal, for "transparent").
    /// </summary>
    public class TokenDisciplineTests
    {
        static string DesignSystemPath => Path.Combine(Application.dataPath, "DesignSystem");

        static readonly Regex VarDefinition = new(@"(--md-[a-z0-9-]+)\s*:", RegexOptions.Compiled);
        static readonly Regex VarUsage = new(@"var\((--md-[a-z0-9-]+)\)", RegexOptions.Compiled);
        static readonly Regex HexColor = new(@"#[0-9a-fA-F]{3,8}\b", RegexOptions.Compiled);
        static readonly Regex RgbaLiteral = new(@"rgba?\(([^)]*)\)", RegexOptions.Compiled);

        static HashSet<string> DefinitionsIn(params string[] files) =>
            files.SelectMany(f => VarDefinition.Matches(File.ReadAllText(f)).Select(m => m.Groups[1].Value))
                 .ToHashSet();

        /// <summary>
        /// Token files that are swapped per theme: the generated M3 color roles plus the
        /// hand-maintained brand extensions (success/warning — see DESIGN_IMPLEMENTATION §3.2).
        /// </summary>
        static string[] ThemeColorFiles(string colorTheme) => new[]
        {
            Path.Combine(DesignSystemPath, "Tokens", $"_colors-{colorTheme}.uss"),
            Path.Combine(DesignSystemPath, "Tokens", $"_brand-{colorTheme}.uss"),
        };

        static string[] TokenFiles(string colorTheme) => ThemeColorFiles(colorTheme).Concat(new[]
        {
            Path.Combine(DesignSystemPath, "Tokens", "_shape.uss"),
            Path.Combine(DesignSystemPath, "Tokens", "_state.uss"),
            Path.Combine(DesignSystemPath, "Tokens", "_motion.uss"),
        }).ToArray();

        static string UiScreensPath => Path.Combine(Application.dataPath, "UI");

        static IEnumerable<string> ComponentUssFiles()
        {
            var files = Directory.GetFiles(Path.Combine(DesignSystemPath, "Components"), "*.uss", SearchOption.AllDirectories)
                .Append(Path.Combine(DesignSystemPath, "Gallery", "Gallery.uss"));
            // App-layer screens (Assets/UI) follow the same token discipline as components.
            if (Directory.Exists(UiScreensPath))
                files = files.Concat(Directory.GetFiles(UiScreensPath, "*.uss", SearchOption.AllDirectories));
            return files;
        }

        [Test]
        public void LightAndDarkThemes_DefineIdenticalTokenSets()
        {
            var light = DefinitionsIn(ThemeColorFiles("light"));
            var dark = DefinitionsIn(ThemeColorFiles("dark"));
            Assert.That(light.SetEquals(dark), Is.True,
                "themes drifted — only in light: [" + string.Join(", ", light.Except(dark)) +
                "], only in dark: [" + string.Join(", ", dark.Except(light)) + "]");
            Assert.That(light, Is.Not.Empty);
        }

        [Test]
        public void EveryVarUsedByComponents_IsDefinedInTokens()
        {
            var defined = DefinitionsIn(TokenFiles("light"));
            var failures = new List<string>();
            foreach (var file in ComponentUssFiles())
            {
                foreach (Match m in VarUsage.Matches(File.ReadAllText(file)))
                {
                    if (!defined.Contains(m.Groups[1].Value))
                        failures.Add($"{Path.GetFileName(file)}: {m.Groups[1].Value}");
                }
            }
            Assert.That(failures, Is.Empty, "undefined tokens referenced:\n" + string.Join("\n", failures));
        }

        [Test]
        public void ComponentUss_HasNoHardcodedColors()
        {
            var failures = new List<string>();
            foreach (var file in ComponentUssFiles())
            {
                string text = File.ReadAllText(file);
                foreach (Match m in HexColor.Matches(text))
                    failures.Add($"{Path.GetFileName(file)}: {m.Value}");
                foreach (Match m in RgbaLiteral.Matches(text))
                {
                    // rgba(0, 0, 0, 0) = transparent is the single allowed literal.
                    var args = m.Groups[1].Value.Split(',').Select(s => s.Trim()).ToArray();
                    if (!(args.Length == 4 && args.All(a => a == "0")))
                        failures.Add($"{Path.GetFileName(file)}: {m.Value}");
                }
            }
            Assert.That(failures, Is.Empty,
                "hard-coded colors in component USS (use tokens):\n" + string.Join("\n", failures));
        }

        [Test]
        public void ThemeFiles_ImportTheSameComponentStylesheets()
        {
            var import = new Regex("@import url\\(\"([^\"]+)\"\\);");
            // _colors-* and _brand-* are the per-theme token files; everything else must match.
            string Normalize(string path) =>
                string.Join("\n", import.Matches(File.ReadAllText(Path.Combine(DesignSystemPath, path)))
                    .Select(m => m.Groups[1].Value)
                    .Where(u => !u.Contains("_colors-") && !u.Contains("_brand-")));
            Assert.That(Normalize("Theme-Light.tss"), Is.EqualTo(Normalize("Theme-Dark.tss")),
                "Theme-Light.tss and Theme-Dark.tss import lists drifted " +
                "(they must differ only in _colors-* and _brand-*)");

            // ...and each theme must actually import its own side of those two.
            foreach (var theme in new[] { "light", "dark" })
            {
                string text = File.ReadAllText(Path.Combine(DesignSystemPath, $"Theme-{char.ToUpper(theme[0])}{theme.Substring(1)}.tss"));
                foreach (var token in new[] { $"_colors-{theme}.uss", $"_brand-{theme}.uss" })
                    Assert.That(text, Does.Contain(token), $"Theme-{theme} does not import {token}");
            }
        }

        // ---- Interaction-state layers ---------------------------------------

        static string StateTokenValue(string name)
        {
            string text = File.ReadAllText(Path.Combine(DesignSystemPath, "Tokens", "_state.uss"));
            var m = Regex.Match(text, Regex.Escape(name) + @"\s*:\s*([0-9.]+)\s*;");
            Assert.That(m.Success, Is.True, name + " is not defined in _state.uss");
            return m.Groups[1].Value;
        }

        /// <summary>
        /// The focus layer is deliberately invisible. This app has no keyboard or d-pad
        /// navigation, so the only thing that ever focuses a control is a tap — and
        /// nothing blurs it afterwards. At M3's 0.10 (the same value as pressed) the
        /// last-tapped chip, button or card therefore kept a pressed-looking veil until
        /// something else was touched. If this fails because someone restored 0.10,
        /// read the comment in _state.uss first: the rules are all still in place so
        /// that restoring it is one token, but it needs a touch-vs-key distinction with it.
        /// </summary>
        [Test]
        public void FocusStateLayer_IsInvisible_BecauseOnlyATapEverFocusesAControlHere()
        {
            Assert.That(float.Parse(StateTokenValue("--md-sys-state-focus-opacity"),
                    System.Globalization.CultureInfo.InvariantCulture), Is.Zero);
            // The feedback that IS wanted is untouched.
            Assert.That(StateTokenValue("--md-sys-state-hover-opacity"), Is.EqualTo("0.08"));
            Assert.That(StateTokenValue("--md-sys-state-pressed-opacity"), Is.EqualTo("0.10"));
        }

        /// <summary>
        /// A zero focus layer is only safe because of rule ORDER. A pointer-down both
        /// focuses and presses a control, the three state rules have equal specificity,
        /// and the later one wins — so every sheet must declare <c>:focus</c> BEFORE
        /// <c>:active</c>, or the invisible focus layer would override the pressed one
        /// and tapping would give no feedback at all. Each sheet also keeps its
        /// <c>:focus</c> rule (rather than dropping it now that it resolves to 0), so
        /// restoring a visible focus state stays a one-token change.
        /// </summary>
        [Test]
        public void EveryStateLayerSheet_DeclaresFocusBeforePressed_SoATapStillShowsPressed()
        {
            var usage = new Regex(@"opacity:\s*var\(--md-sys-state-(hover|focus|pressed)-opacity\)");
            var failures = new List<string>();
            int sheetsWithFocus = 0;

            foreach (var file in ComponentUssFiles())
            {
                var states = usage.Matches(File.ReadAllText(file)).Select(m => m.Groups[1].Value).ToList();
                if (!states.Contains("focus"))
                    continue;
                sheetsWithFocus++;
                for (int i = 0; i < states.Count; i++)
                {
                    if (states[i] != "focus")
                        continue;
                    if (i + 1 >= states.Count || states[i + 1] != "pressed")
                        failures.Add($"{Path.GetFileName(file)}: a :focus state-layer rule is not followed " +
                                     "by its :active (pressed) rule — [" + string.Join(", ", states) + "]");
                }
            }

            Assert.That(failures, Is.Empty, string.Join("\n", failures));
            Assert.That(sheetsWithFocus, Is.GreaterThanOrEqualTo(17),
                "the :focus state-layer rules are kept on purpose — see _state.uss");
        }
    }
}

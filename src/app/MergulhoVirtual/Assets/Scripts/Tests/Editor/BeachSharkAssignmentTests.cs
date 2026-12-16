using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using NUnit.Framework;
using UnityEditor;

/// <summary>
/// Which sharks belong to which beach is written down twice, and nothing but
/// these tests keeps the two copies together:
/// <list type="bullet">
/// <item><b>MainScene.unity</b> — the <c>Beach Shark Spawner</c> component's
/// <c>Beaches</c> list (beach name → shark prefabs). This is what appears in
/// AR.</item>
/// <item><b>Resources/beaches_content.json</b> — each beach's <c>species</c>
/// list (species keys). This is what the Praia detalhe screen shows as "Espécies
/// comuns".</item>
/// </list>
/// The rules pinned here: every beach in places.json has at least one shark in
/// both, both name only beaches and species that exist, and the two agree beach
/// by beach (a prefab's file name IS its species key).
///
/// <para>The scene is read as text rather than opened: opening MainScene from a
/// test would run its edit-mode components and, in an interactive editor, could
/// close the scene the user has open. The cost is a small YAML reader below; if
/// Unity ever changes how it writes the list, these tests fail loudly with "no
/// spawner found" rather than pass silently.</para>
/// </summary>
public class BeachSharkAssignmentTests
{
    const string ScenePath = "Assets/Scenes/MainScene.unity";
    const string SpawnerScriptPath = "Assets/Scripts/BeachSharkSpawner.cs";
    const string PrefabFolder = "Assets/Prefabs/Sharks/";
    const string AnimalFolder = "Assets/Resources/Animals/";

    Dictionary<string, List<string>> scene;
    List<string> sceneBeachNamesInOrder;
    List<string> places;

    [OneTimeSetUp]
    public void LoadEverything()
    {
        scene = ReadSpawnerAssignments(out sceneBeachNamesInOrder);
        places = ReverseGeocoding.GetAllPlaceNames();
        BeachContentLibrary.Reload();
    }

    // ---- MainScene: Beach Shark Spawner > Beaches ---------------------------

    [Test]
    public void Scene_EveryBeachInPlacesJson_HasAtLeastOneShark()
    {
        Assert.That(places, Is.Not.Empty, "places.json loaded no beaches");
        var missing = places.Where(p => !scene.TryGetValue(p, out var sharks) || sharks.Count == 0).ToList();
        Assert.That(missing, Is.Empty,
            "Beaches with no shark in MainScene > Beach Shark Spawner > Beaches: " + string.Join(", ", missing));
    }

    [Test]
    public void Scene_NamesOnlyBeachesThatExist_AndEachOnlyOnce()
    {
        var unknown = sceneBeachNamesInOrder.Where(n => !places.Contains(n)).ToList();
        Assert.That(unknown, Is.Empty,
            "Spawner entries whose name is not a places.json `name` (accents and case matter): " + string.Join(", ", unknown));

        var duplicated = sceneBeachNamesInOrder.GroupBy(n => n).Where(g => g.Count() > 1).Select(g => g.Key).ToList();
        Assert.That(duplicated, Is.Empty,
            "Beaches listed more than once in the spawner (only the first entry is used): " + string.Join(", ", duplicated));
    }

    [Test]
    public void Scene_EveryPrefabIsAShark_WithASpeciesInTheCatalog_AndNoneIsRepeatedOnABeach()
    {
        foreach (var pair in scene)
        {
            foreach (string species in pair.Value)
            {
                Assert.That(species, Is.Not.Empty,
                    $"'{pair.Key}' references a prefab that is missing or is not under {PrefabFolder}");
                Assert.That(File.Exists(AnimalFolder + species + ".asset"), Is.True,
                    $"'{pair.Key}' spawns '{species}', which has no AnimalDef at {AnimalFolder}{species}.asset");
            }
            Assert.That(pair.Value.Distinct().Count(), Is.EqualTo(pair.Value.Count),
                $"'{pair.Key}' lists the same shark twice");
        }
    }

    /// <summary>
    /// A model file can carry the camera and lamp of the 3D scene it was
    /// exported from (Blender's default scene has both), and Unity imports them
    /// as live components unless the model's Import Cameras / Import Lights are
    /// off. A shark that brings its own Camera draws that camera's view over the
    /// AR camera the moment it is spawned — the whole screen turns into a flat
    /// colour and the app looks like it switched the camera off. Seen on device
    /// 2026-12-14 with nurse_shark.fbx, on every beach that has a nurse shark.
    /// The same prefabs feed the species 3D viewer (AnimalDef.prefab).
    /// </summary>
    [Test]
    public void SharkPrefabs_CarryNoCameraLightOrAudioListener()
    {
        string[] guids = AssetDatabase.FindAssets("t:Prefab", new[] { PrefabFolder.TrimEnd('/') });
        Assert.That(guids, Is.Not.Empty, $"No prefabs found under {PrefabFolder}");

        var offenders = new List<string>();
        foreach (string guid in guids)
        {
            string path = AssetDatabase.GUIDToAssetPath(guid);
            var prefab = AssetDatabase.LoadAssetAtPath<UnityEngine.GameObject>(path);
            Assert.That(prefab, Is.Not.Null, $"{path} did not load");

            foreach (var c in prefab.GetComponentsInChildren<UnityEngine.Camera>(true))
                offenders.Add($"{path}: Camera on '{c.name}'");
            foreach (var l in prefab.GetComponentsInChildren<UnityEngine.Light>(true))
                offenders.Add($"{path}: Light on '{l.name}'");
            foreach (var a in prefab.GetComponentsInChildren<UnityEngine.AudioListener>(true))
                offenders.Add($"{path}: AudioListener on '{a.name}'");
        }

        Assert.That(offenders, Is.Empty,
            "Shark prefabs must not bring scene components of their own. Turn off Import Cameras / " +
            "Import Lights on the model (importCameras / importLights in its .fbx.meta):\n  " +
            string.Join("\n  ", offenders));
    }

    // ---- beaches_content.json ----------------------------------------------

    [Test]
    public void Content_EveryBeachInPlacesJson_ListsAtLeastOneKnownSpecies()
    {
        foreach (string place in places)
        {
            var content = BeachContentLibrary.Find(place);
            Assert.That(content, Is.Not.Null, $"beaches_content.json has no entry for '{place}'");
            Assert.That(content.Species, Is.Not.Empty, $"beaches_content.json lists no species for '{place}'");
            foreach (var species in content.Species)
            {
                Assert.That(File.Exists(AnimalFolder + species.SpeciesKey + ".asset"), Is.True,
                    $"'{place}' lists species '{species.SpeciesKey}', which has no AnimalDef at {AnimalFolder}");
            }
        }
    }

    [Test]
    public void Content_EveryBeachInPlacesJson_HasCoexistenceTips()
    {
        foreach (string place in places)
        {
            var content = BeachContentLibrary.Find(place);
            Assert.That(content, Is.Not.Null, $"beaches_content.json has no entry for '{place}'");
            Assert.That(content.Tips, Is.Not.Empty,
                $"beaches_content.json has no \"tips\" for '{place}' — the \"Dicas de convivência\" section would vanish");
        }
    }

    // ---- The two copies agree ----------------------------------------------

    [Test]
    public void SceneAndContent_ListTheSameSpecies_BeachByBeach()
    {
        foreach (string place in places)
        {
            var content = BeachContentLibrary.Find(place);
            var listed = content == null
                ? new List<string>()
                : content.Species.Select(s => s.SpeciesKey).OrderBy(k => k).ToList();
            var spawned = scene.TryGetValue(place, out var sharks)
                ? sharks.OrderBy(k => k).ToList()
                : new List<string>();

            Assert.That(spawned, Is.EqualTo(listed),
                $"'{place}': the AR spawner (MainScene) and beaches_content.json disagree. " +
                $"Scene: [{string.Join(", ", spawned)}]  content: [{string.Join(", ", listed)}]");
        }
    }

    // ---- The YAML reader ----------------------------------------------------

    [Test]
    public void YamlScalar_DecodesTheFormsUnityWrites()
    {
        Assert.That(DecodeYamlScalar("Praia do Sancho"), Is.EqualTo("Praia do Sancho"));
        Assert.That(DecodeYamlScalar("\"Ba\\xEDa dos Porcos\""), Is.EqualTo("Baía dos Porcos"));
        Assert.That(DecodeYamlScalar("\"Praia do Le\\u00E3o\""), Is.EqualTo("Praia do Leão"));
        Assert.That(DecodeYamlScalar("'Praia d''Água'"), Is.EqualTo("Praia d'Água"));
        Assert.That(DecodeYamlScalar("\"a \\\"b\\\" \\\\ c\""), Is.EqualTo("a \"b\" \\ c"));
    }

    /// <summary>
    /// Beach name → species keys (prefab file names), read from the serialized
    /// <c>beaches</c> list of the BeachSharkSpawner in MainScene. A prefab that
    /// does not resolve to a file under Prefabs/Sharks becomes an empty key,
    /// which the tests above report.
    /// </summary>
    static Dictionary<string, List<string>> ReadSpawnerAssignments(out List<string> namesInOrder)
    {
        namesInOrder = new List<string>();
        var result = new Dictionary<string, List<string>>();

        string scriptGuid = AssetDatabase.AssetPathToGUID(SpawnerScriptPath);
        Assert.That(scriptGuid, Is.Not.Empty, $"{SpawnerScriptPath} not found");

        // One YAML document per serialized object; the spawner is the
        // MonoBehaviour whose m_Script is BeachSharkSpawner.cs.
        string[] documents = File.ReadAllText(ScenePath).Split(new[] { "\n--- " }, System.StringSplitOptions.None);
        string spawner = documents.FirstOrDefault(d => d.Contains("m_Script: {fileID: 11500000, guid: " + scriptGuid));
        Assert.That(spawner, Is.Not.Null, $"No BeachSharkSpawner component found in {ScenePath}");

        var nameLine = new Regex(@"^  - beachName:\s*(.*)$");
        var prefabLine = new Regex(@"^    - \{fileID: -?\d+, guid: ([0-9a-f]{32}), type: \d+\}");

        List<string> current = null;
        bool inList = false;
        foreach (string rawLine in spawner.Split('\n'))
        {
            string line = rawLine.TrimEnd('\r');
            if (!inList)
            {
                inList = line == "  beaches:";
                continue;
            }

            Match name = nameLine.Match(line);
            if (name.Success)
            {
                string beach = DecodeYamlScalar(name.Groups[1].Value.Trim());
                namesInOrder.Add(beach);
                current = new List<string>();
                // First entry wins, like List.Find in the spawner.
                if (!result.ContainsKey(beach)) result[beach] = current;
                continue;
            }

            Match prefab = prefabLine.Match(line);
            if (prefab.Success && current != null)
            {
                string path = AssetDatabase.GUIDToAssetPath(prefab.Groups[1].Value);
                bool isShark = !string.IsNullOrEmpty(path) && path.StartsWith(PrefabFolder) && File.Exists(path);
                current.Add(isShark ? Path.GetFileNameWithoutExtension(path) : "");
                continue;
            }

            // Anything indented deeper than the list belongs to the current
            // entry ("    sharkPrefabs:", an empty "[]", a null slot). The first
            // line back at field level ends the list.
            if (!line.StartsWith("   ")) break;
        }

        return result;
    }

    /// <summary>Plain, double-quoted (\xNN, \uNNNN, \", \\) and single-quoted ('') YAML scalars.</summary>
    static string DecodeYamlScalar(string text)
    {
        if (text.Length >= 2 && text[0] == '\'' && text[text.Length - 1] == '\'')
            return text.Substring(1, text.Length - 2).Replace("''", "'");

        if (text.Length < 2 || text[0] != '"' || text[text.Length - 1] != '"') return text;

        var sb = new StringBuilder();
        for (int i = 1; i < text.Length - 1; i++)
        {
            char c = text[i];
            if (c != '\\' || i + 1 >= text.Length - 1)
            {
                sb.Append(c);
                continue;
            }

            char kind = text[++i];
            int digits = kind == 'x' ? 2 : kind == 'u' ? 4 : 0;
            if (digits > 0 && i + digits < text.Length - 1 &&
                int.TryParse(text.Substring(i + 1, digits), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out int code))
            {
                sb.Append((char)code);
                i += digits;
            }
            else
            {
                sb.Append(kind);   // \" and \\ (and anything else, taken literally)
            }
        }
        return sb.ToString();
    }
}

using NUnit.Framework;
using UnityEngine;

/// <summary>
/// <see cref="UiServiceAdapters.SpeciesModelViewerAdapter"/> — only the turntable
/// reset: the turntable is shared by every species, so whatever one viewing left
/// on it must not be the next one's starting pose.
///
/// The rig is a stand-in built here (a camera and a "Turntable" child, which is
/// all the adapter looks for), not the scene's AnimalViewerRig. Nothing is
/// rendered. The adapter is deliberately never Hidden/Disposed: unmounting uses
/// <c>Object.Destroy</c>, which EditMode rejects — destroying the rig takes the
/// mounted model with it.
/// </summary>
public class SpeciesModelViewerAdapterTests
{
    static readonly Quaternion AuthoredRotation = Quaternion.Euler(0f, 30f, 0f);

    GameObject rig;
    Transform turntable;

    [SetUp]
    public void SetUp()
    {
        rig = new GameObject("AnimalViewerRig (test)");

        var cameraGo = new GameObject("ViewerCamera");
        cameraGo.transform.SetParent(rig.transform, false);
        cameraGo.transform.localPosition = new Vector3(0f, 0f, -5f);
        cameraGo.AddComponent<Camera>();

        turntable = new GameObject("Turntable").transform;
        turntable.SetParent(rig.transform, false);
        turntable.localRotation = AuthoredRotation;

        // The scene's rig is normally inactive; the adapter must cope.
        rig.SetActive(false);
    }

    [TearDown]
    public void TearDown()
    {
        if (rig != null) Object.DestroyImmediate(rig);
    }

    static void AssertRotation(Quaternion actual, Quaternion expected, string message)
    {
        Assert.That(Quaternion.Angle(actual, expected), Is.LessThan(0.01f), message);
    }

    [Test]
    public void Rotate_SpinsTheTurntable()
    {
        var adapter = new UiServiceAdapters.SpeciesModelViewerAdapter(rig);
        Assert.That(adapter.IsAvailable, Is.True);

        adapter.Rotate(200f);

        Assert.That(Quaternion.Angle(turntable.localRotation, AuthoredRotation), Is.GreaterThan(10f),
            "precondition for the reset tests: a drag really moves the turntable");
    }

    [Test]
    public void Show_StartsFromTheAuthoredPose_NotThePreviousSpin()
    {
        // Any species the catalog can actually mount.
        string speciesKey = null;
        foreach (var def in Resources.LoadAll<AnimalDef>("Animals"))
        {
            if (def != null && def.prefab != null) { speciesKey = def.name; break; }
        }
        if (speciesKey == null) Assert.Ignore("No AnimalDef with a prefab under Resources/Animals.");

        var adapter = new UiServiceAdapters.SpeciesModelViewerAdapter(rig);
        adapter.Rotate(200f);

        Assert.That(adapter.Show(speciesKey), Is.True);

        AssertRotation(turntable.localRotation, AuthoredRotation,
            "a species opened after another was spun must not inherit the spin");
    }

    [Test]
    public void Show_ResetsThePose_EvenWhenTheSpeciesHasNoModel()
    {
        var adapter = new UiServiceAdapters.SpeciesModelViewerAdapter(rig);
        adapter.Rotate(200f);

        // Logs a warning (not an error) and refuses; the screen drops the section.
        Assert.That(adapter.Show("__no_such_species__"), Is.False);

        AssertRotation(turntable.localRotation, AuthoredRotation,
            "the reset happens before the model lookup");
    }
}

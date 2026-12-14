using NUnit.Framework;
using UnityEngine;

/// <summary>
/// <see cref="UiServiceAdapters.ArAnimalCallAdapter"/> — the Mergulho HUD's
/// "Chamar tubarões" chip reaching <see cref="BeachSharkSpawner"/>. The adapter
/// is a one-line pass-through, so what is pinned here is the part the
/// composition root and the HUD rely on: it never throws, and it answers
/// <c>false</c> whenever there is nothing to call, which is what makes the HUD
/// say "no sharks here" instead of promising an arrival.
///
/// What a call does to the animals themselves (where they go, how they glide)
/// is the spawner's business and is covered with the rest of the placement in
/// <see cref="ArViewModeTests"/>.
/// </summary>
public class ArAnimalCallAdapterTests
{
    GameObject host;

    [TearDown]
    public void TearDown()
    {
        if (host != null) Object.DestroyImmediate(host);
        host = null;
    }

    [Test]
    public void ANullSpawner_IsSurvivable_AndAnswersFalse()
    {
        var adapter = new UiServiceAdapters.ArAnimalCallAdapter(null);

        bool called = true;
        Assert.DoesNotThrow(() => called = adapter.CallAnimals());
        Assert.That(called, Is.False);
    }

    /// <summary>
    /// A spawner that has spawned nothing: no beach is resolved (its
    /// <c>OnEnable</c> does not even run in EditMode), so there is no animal to
    /// bring and the answer has to be false — with nothing created under it.
    /// </summary>
    [Test]
    public void ASpawnerWithNoAnimals_AnswersFalse_AndSpawnsNothing()
    {
        host = new GameObject("Beach Shark Spawner (adapter test)");
        var spawner = host.AddComponent<BeachSharkSpawner>();
        var adapter = new UiServiceAdapters.ArAnimalCallAdapter(spawner);

        bool called = true;
        Assert.DoesNotThrow(() => called = adapter.CallAnimals());

        Assert.That(called, Is.False);
        Assert.That(host.transform.childCount, Is.EqualTo(0));
    }
}

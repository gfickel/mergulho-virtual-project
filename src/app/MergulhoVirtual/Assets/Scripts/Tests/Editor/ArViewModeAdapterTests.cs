using NUnit.Framework;
using UnityEngine;

/// <summary>
/// <see cref="UiServiceAdapters.ArViewModeAdapter"/> — the only place the UI
/// layer's "free walk on/off" bool is mapped to <see cref="ArViewMode"/>, so the
/// mapping is pinned here in both directions, along with the null tolerance the
/// composition root relies on.
///
/// The controller under test has no SpuriousMotionGate beside it, so it is
/// inert towards the rig (it logs one warning saying so) but still stores,
/// reports and persists the mode — which is all the adapter touches.
/// </summary>
public class ArViewModeAdapterTests
{
    GameObject host;
    ArViewModeController controller;

    bool hadSavedMode;
    int savedMode;

    [SetUp]
    public void SetUp()
    {
        // The controller persists through PlayerPrefs, which in the editor is the
        // developer's real store: remember whatever is there and put it back.
        hadSavedMode = PlayerPrefs.HasKey(ArViewModeController.PrefsKey);
        savedMode = PlayerPrefs.GetInt(ArViewModeController.PrefsKey, 0);
        PlayerPrefs.DeleteKey(ArViewModeController.PrefsKey);

        host = new GameObject("ARStabilization (adapter test)");
        controller = host.AddComponent<ArViewModeController>();
    }

    [TearDown]
    public void TearDown()
    {
        if (host != null) Object.DestroyImmediate(host);

        if (hadSavedMode) PlayerPrefs.SetInt(ArViewModeController.PrefsKey, savedMode);
        else PlayerPrefs.DeleteKey(ArViewModeController.PrefsKey);
        PlayerPrefs.Save();
    }

    [Test]
    public void FreeWalk_MirrorsTheControllersMode()
    {
        var adapter = new UiServiceAdapters.ArViewModeAdapter(controller);
        Assert.That(adapter.FreeWalk, Is.False, "SeaLocked is the default");

        controller.SetMode(ArViewMode.FreeWalk);
        Assert.That(adapter.FreeWalk, Is.True);

        controller.SetMode(ArViewMode.SeaLocked);
        Assert.That(adapter.FreeWalk, Is.False);
    }

    [Test]
    public void SetFreeWalk_SetsTheMatchingMode()
    {
        var adapter = new UiServiceAdapters.ArViewModeAdapter(controller);

        adapter.SetFreeWalk(true);
        Assert.That(controller.Mode, Is.EqualTo(ArViewMode.FreeWalk));

        adapter.SetFreeWalk(false);
        Assert.That(controller.Mode, Is.EqualTo(ArViewMode.SeaLocked));
    }

    [Test]
    public void Changed_FollowsTheControllersEvent_OnlyOnARealChange()
    {
        var adapter = new UiServiceAdapters.ArViewModeAdapter(controller);
        int changed = 0;
        adapter.Changed += () => changed++;

        adapter.SetFreeWalk(false); // already off
        Assert.That(changed, Is.EqualTo(0));

        adapter.SetFreeWalk(true);
        Assert.That(changed, Is.EqualTo(1));

        controller.SetMode(ArViewMode.SeaLocked); // not through the adapter
        Assert.That(changed, Is.EqualTo(2));
    }

    [Test]
    public void Dispose_StopsForwarding()
    {
        var adapter = new UiServiceAdapters.ArViewModeAdapter(controller);
        int changed = 0;
        adapter.Changed += () => changed++;

        adapter.Dispose();
        controller.SetMode(ArViewMode.FreeWalk);

        Assert.That(changed, Is.EqualTo(0));
    }

    [Test]
    public void ANullController_IsSurvivable()
    {
        var adapter = new UiServiceAdapters.ArViewModeAdapter(null);
        int changed = 0;
        adapter.Changed += () => changed++;

        Assert.That(adapter.FreeWalk, Is.False);
        Assert.DoesNotThrow(() => adapter.SetFreeWalk(true));
        Assert.That(adapter.FreeWalk, Is.False);
        Assert.That(changed, Is.EqualTo(0));
        Assert.DoesNotThrow(adapter.Dispose);
    }
}

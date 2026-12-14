using NUnit.Framework;

/// <summary>
/// <see cref="SeaDetector.LayersForFrame"/>: how many model layers one frame
/// schedules when a classification is spread over time. The model itself needs
/// a GPU and is exercised on device (the <c>sea_cost</c> diagnostics event);
/// this pins the arithmetic that decides the per-frame share.
/// </summary>
public class SeaDetectorScheduleTests
{
    const int Layers = 488;   // the shipped MobileCLIP image encoder

    [Test]
    public void SpreadOfZero_SchedulesTheWholeModelAtOnce()
    {
        Assert.That(SeaDetector.LayersForFrame(Layers, 1f / 60f, 0f), Is.EqualTo(Layers));
        Assert.That(SeaDetector.LayersForFrame(Layers, 1f / 60f, -1f), Is.EqualTo(Layers));
    }

    [Test]
    public void At60Fps_APointEightSecondSpread_IsAboutTenLayersAFrame()
    {
        // The setting measured on device: 10 a frame held a flat 60.0 fps.
        Assert.That(SeaDetector.LayersForFrame(Layers, 1f / 60f, 0.8f), Is.InRange(10, 11));
    }

    [Test]
    public void TheShareScalesWithFrameTime_SoTheSpreadTakesTheSameWallTime()
    {
        int at120 = SeaDetector.LayersForFrame(Layers, 1f / 120f, 0.8f);
        int at60 = SeaDetector.LayersForFrame(Layers, 1f / 60f, 0.8f);
        int at30 = SeaDetector.LayersForFrame(Layers, 1f / 30f, 0.8f);

        Assert.That(at120, Is.LessThan(at60));
        Assert.That(at60, Is.LessThan(at30));

        // Frames needed x frame time: never longer than the spread, and (the
        // share is rounded UP to whole layers) not much shorter — 0.68 s at
        // 120 fps, 0.75 s at 60, 0.80 s at 30.
        Assert.That(System.Math.Ceiling(Layers / (double)at120) / 120.0, Is.InRange(0.65, 0.8001));
        Assert.That(System.Math.Ceiling(Layers / (double)at60) / 60.0, Is.InRange(0.65, 0.8001));
        Assert.That(System.Math.Ceiling(Layers / (double)at30) / 30.0, Is.InRange(0.65, 0.8001));
    }

    [Test]
    public void ALongOrBogusFrame_DoesNotScheduleEverythingAtOnce()
    {
        // Clamped to 1/20 s: a 3 s frame gets the share of a 50 ms one.
        int stalled = SeaDetector.LayersForFrame(Layers, 3f, 0.8f);
        Assert.That(stalled, Is.EqualTo(SeaDetector.LayersForFrame(Layers, 1f / 20f, 0.8f)));
        Assert.That(stalled, Is.LessThan(Layers / 10));
    }

    [Test]
    public void AZeroOrTinyFrame_StillAdvances()
    {
        Assert.That(SeaDetector.LayersForFrame(Layers, 0f, 0.8f), Is.GreaterThanOrEqualTo(1));
        Assert.That(SeaDetector.LayersForFrame(Layers, 0f, 100f), Is.EqualTo(1));
    }

    [Test]
    public void NeverMoreThanTheModelHas_AndNeverLessThanOne()
    {
        Assert.That(SeaDetector.LayersForFrame(5, 1f / 20f, 0.01f), Is.EqualTo(5));
        Assert.That(SeaDetector.LayersForFrame(0, 1f / 60f, 0.8f), Is.EqualTo(1));
    }
}

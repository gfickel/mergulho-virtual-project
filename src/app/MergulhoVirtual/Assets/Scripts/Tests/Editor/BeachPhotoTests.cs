using NUnit.Framework;
using UnityEngine;

/// <summary>
/// Every beach in places.json ships a description, a cover photo and the
/// photo's credit. The photo is loaded the way the app loads it
/// (<c>Resources.Load&lt;Sprite&gt;("Beaches/" + imageName)</c>), so this also
/// catches a photo imported as a plain texture — which is what a hand-copied
/// .jpg becomes without a Sprite-typed .meta, and which loads as null at runtime
/// with no error anywhere.
///
/// <para>The credit is a licence obligation (the photos are CC BY / CC BY-SA
/// from Wikimedia Commons), not decoration: a photo with no credit must not
/// ship.</para>
/// </summary>
public class BeachPhotoTests
{
    [Test]
    public void EveryBeach_HasADescription_APhotoThatLoadsAsASprite_AndItsCredit()
    {
        var places = ReverseGeocoding.GetAllPlaces();
        Assert.That(places, Is.Not.Empty, "places.json loaded no beaches");

        foreach (var place in places)
        {
            Assert.That(string.IsNullOrWhiteSpace(place.description), Is.False,
                $"'{place.name}' has no description in places.json");
            Assert.That(string.IsNullOrWhiteSpace(place.imageName), Is.False,
                $"'{place.name}' has no imageName in places.json");
            Assert.That(Resources.Load<Sprite>("Beaches/" + place.imageName), Is.Not.Null,
                $"'{place.name}': Resources/Beaches/{place.imageName} is missing or is not imported as a Sprite");
            Assert.That(string.IsNullOrWhiteSpace(place.photoCredit), Is.False,
                $"'{place.name}' has a photo but no photoCredit in places.json");
        }
    }
}

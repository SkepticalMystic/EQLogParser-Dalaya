namespace EQLogParser;

// Raid Damage answers "whose pet is this?" from one registry merged out of the live session and every source (PlayerRegistry.MergeFrom).
// A Dalaya named pet that a source only saw acting is held there as "No Owner", which used to overwrite the owner the live session knew.
[TestClass]
public class RaidPetOwnerMergeTest
{
  private const string Pet = "Mergepet";

  [TestCleanup]
  public void Cleanup() => IdentityOverrideStore.Instance.Remove(Pet);

  private static PlayerRegistry Owning(string owner)
  {
    var registry = PlayerRegistry.CreateIsolated();
    registry.AddPetToPlayer(Pet, owner);
    return registry;
  }

  // what the parser's trailing-space signal leaves in a source's registry
  private static PlayerRegistry SeenActing()
  {
    var registry = PlayerRegistry.CreateIsolated();
    registry.AddVerifiedPet(Pet + " ");
    return registry;
  }

  private static string Merged(params PlayerRegistry[] registries)
  {
    var display = PlayerRegistry.CreateIsolated();
    foreach (var registry in registries) display.MergeFrom(registry);
    return display.GetPlayerFromPet(Pet);
  }

  [TestMethod]
  public void ASourceWithNoOwnerKeepsTheKnownOne()
  {
    Assert.IsTrue(Labels.IsUnassignedOwner(SeenActing().GetPlayerFromPet(Pet)), "precondition: the source holds a placeholder");
    Assert.AreEqual("Ezran", Merged(Owning("Ezran"), SeenActing()));
    Assert.AreEqual("Ezran", Merged(SeenActing(), Owning("Ezran")));
  }

  [TestMethod]
  public void TheUsersChosenOwnerWinsOverWhatARegistryHolds()
  {
    var source = Owning("Otherperson");
    IdentityOverrideStore.Instance.Set(Pet, IdentityKind.Pet, "Ezran");

    Assert.AreEqual("Ezran", Merged(source));
  }
}

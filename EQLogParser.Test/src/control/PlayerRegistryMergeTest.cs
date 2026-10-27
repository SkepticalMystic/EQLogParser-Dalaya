using EQLogParser;

namespace EQLogParserTest
{
  // PlayerRegistry.MergeFrom is how the Raid Damage window builds one display registry out of the live session and every source: the
  // embedded panes read class and pet knowledge from it, so what a source learned has to arrive and a better history must win.
  [TestClass]
  public class PlayerRegistryMergeTest
  {
    private const string ClassName = "Cleric";

    [TestInitialize]
    public void Setup()
    {
      var original = CombatRecordLookup.IsValidClassName;
      CombatRecordLookup.IsValidClassName = name => name == ClassName || name == "Wizard";
      TestContext.Properties["restore"] = original;
    }

    [TestCleanup]
    public void Cleanup() => CombatRecordLookup.IsValidClassName = (Func<string, bool>)TestContext.Properties["restore"]!;

    public TestContext TestContext { get; set; } = null!;

    [TestMethod]
    public void MergeFrom_CarriesClassPlayersAndPets_SoTheEmbeddedPanesCanShowThem()
    {
      var source = PlayerRegistry.CreateIsolated();
      source.AddVerifiedPlayer("Rome", 1000.0);
      source.SetActivePlayerClass("Rome", ClassName, 2, 1000.0);
      source.AddPetToPlayerIfUnmapped("Fluffy", "Rome");

      var display = PlayerRegistry.CreateIsolated();
      Assert.AreEqual(string.Empty, display.GetPlayerClass("Rome", 1000.0), "sanity: the display registry starts blank");

      display.MergeFrom(source);

      Assert.AreEqual(ClassName, display.GetPlayerClass("Rome", 1000.0));
      Assert.IsTrue(display.IsVerifiedPlayer("Rome"));
      Assert.AreEqual("Rome", display.GetPlayerFromPet("Fluffy"));
    }

    [TestMethod]
    public void MergeFrom_KeepsAClassWindowAlreadyHeld_WhenTheOtherHasNoMoreHistory()
    {
      var first = PlayerRegistry.CreateIsolated();
      first.SetActivePlayerClass("Rome", ClassName, 2, 1000.0);

      var second = PlayerRegistry.CreateIsolated();
      second.SetActivePlayerClass("Rome", "Wizard", 2, 1000.0);

      var display = PlayerRegistry.CreateIsolated();
      display.MergeFrom(first);
      display.MergeFrom(second);

      Assert.AreEqual(ClassName, display.GetPlayerClass("Rome", 1000.0), "the order of merging is the order of precedence: the live session first, then the sources");
    }

    [TestMethod]
    public void MergeFrom_Itself_IsANoOp()
    {
      var registry = PlayerRegistry.CreateIsolated();
      registry.SetActivePlayerClass("Rome", ClassName, 2, 1000.0);
      registry.MergeFrom(registry);
      Assert.AreEqual(ClassName, registry.GetPlayerClass("Rome", 1000.0));
    }
  }
}

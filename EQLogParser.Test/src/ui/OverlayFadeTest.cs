using EQLogParser;

namespace EQLogParserTest
{
  [TestClass]
  public class OverlayFadeTest
  {
    [TestMethod]
    public void NoFade_StaysSolidUntilRemoved()
    {
      Assert.AreEqual(1.0, OverlayFade.GetOpacity(0, 1000, 0));
      Assert.AreEqual(1.0, OverlayFade.GetOpacity(999, 1000, 0));
    }

    [TestMethod]
    public void Fade_CoversOnlyTheTailOfTheDelay()
    {
      Assert.AreEqual(1.0, OverlayFade.GetOpacity(0, 1000, 200));
      Assert.AreEqual(1.0, OverlayFade.GetOpacity(800, 1000, 200));
      Assert.AreEqual(0.5, OverlayFade.GetOpacity(900, 1000, 200), 1e-9);
      Assert.AreEqual(0.0, OverlayFade.GetOpacity(1000, 1000, 200));
      Assert.AreEqual(0.0, OverlayFade.GetOpacity(1500, 1000, 200));
    }

    [TestMethod]
    public void FadeSeconds_NeverExceedsTheDelayOrGoesNegative()
    {
      Assert.AreEqual(2.0, OverlayFade.GetFadeSeconds(2, 10));
      Assert.AreEqual(3.0, OverlayFade.GetFadeSeconds(8, 3));
      Assert.AreEqual(0.0, OverlayFade.GetFadeSeconds(-1, 3));
    }
  }
}

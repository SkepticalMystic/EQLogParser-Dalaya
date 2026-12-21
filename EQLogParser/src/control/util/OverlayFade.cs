using System;

namespace EQLogParser
{
  // Opacity of a text overlay message as it nears removal. Pure so it can be tested without a window.
  // The fade is the tail of the message's life, not extra time after it: a 10s delay with a 2s fade
  // is 8s solid then 2s fading. Dalaya addition, off by default.
  internal static class OverlayFade
  {
    // All values are Stopwatch ticks. fadeOutTicks <= 0 means no fade: solid until removed.
    internal static double GetOpacity(long now, long removeAt, long fadeOutTicks)
    {
      if (fadeOutTicks <= 0) return 1.0;
      return Math.Clamp((double)(removeAt - now) / fadeOutTicks, 0.0, 1.0);
    }

    // A fade longer than the message's whole life would start partly transparent, so cap it.
    internal static double GetFadeSeconds(double fadeOutSeconds, double delaySeconds) =>
      Math.Clamp(fadeOutSeconds, 0.0, Math.Max(0.0, delaySeconds));
  }
}

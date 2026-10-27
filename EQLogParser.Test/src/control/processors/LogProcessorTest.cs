using System.Collections.Concurrent;

namespace EQLogParser
{
  [TestClass]
  public class LogProcessorTest
  {
    private sealed class NoOpSinks : IChatSink, ITriggerHook
    {
      public void Init() { }
      public void Add(ChatType chat) { }
      public void CheckQuickShare(ChatType chat, string action, double beginTime) { }
    }

    // Regression for the Ezran raid-log hang (2026-07-27): LogProcessor.LinkTo's background consumer used to let any exception
    // from DoPreProcess escape the loop, killing the consumer task while LogReader kept queueing lines into the bounded
    // BlockingCollection - filling it and blocking the reader forever (the app frozen at a fixed "Reading Log.." percentage).
    // Each line is now processed in its own try/catch, so one malformed line is logged and skipped instead of stopping
    // consumption of everything queued after it.
    [TestMethod]
    public void LinkTo_MalformedLineDoesNotStopConsumerFromProcessingLaterLines()
    {
      PipelineHarness.EnsureDataStore();
      ConfigUtil.PlayerName = "Tester";
      DamageLineParser.ResetProcessState();

      var seen = new List<DamageRecord>();
      Action<DamageProcessedEvent> handler = e => seen.Add(e.Record);
      DamageLineParser.EventsDamageProcessed += handler;
      try
      {
        var sinks = new NoOpSinks();
        using var processor = new LogProcessor(sinks, sinks);
        using var collection = new BlockingCollection<LogReaderItem[]>(new ConcurrentQueue<LogReaderItem[]>(), 10);
        processor.LinkTo(collection);

        // Shorter than the 28-char date prefix DoPreProcess unconditionally slices off via `line[27..]`. LogReader gates on
        // Length > 28 before queueing, so production never sends this today - but a future producer bug must not silently
        // kill the whole consumer.
        var goodLine = "[Sun Jul 26 20:00:00 2026] Tester crushes a test boss for 100 points of damage.";
        var dt = DateUtil.ParseStandardDate(goodLine);
        collection.Add([new LogReaderItem("short line", 0, false), new LogReaderItem(goodLine, DateUtil.ToDotNetSeconds(dt), false)]);
        collection.CompleteAdding();

        Assert.IsTrue(processor.Completion.Wait(TimeSpan.FromSeconds(10)), "the consumer must drain and finish");
        Assert.AreEqual(1, seen.Count, "Consumer should keep processing lines queued after a malformed one instead of dying.");
      }
      finally
      {
        DamageLineParser.EventsDamageProcessed -= handler;
        DamageLineParser.ResetProcessState();
      }
    }
  }
}

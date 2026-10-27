using System.Collections.Concurrent;
using System.IO;

namespace EQLogParser;

/*
 * Dalaya: one Raid Damage source, parsed on the derive engine.
 *
 * A raid night is several logs, each written by a different player, and "you / your" in each means that player. The engine itself keeps
 * its identity memory process-wide and resolves "you" through ConfigUtil.PlayerName, which is right for a live session and wrong for
 * parsing somebody else's file while your own log is open. So a source runs on a lane of its own (ParseLane.Isolated): its own local
 * player, registry, records store and cast trackers, and events nobody else subscribes to. Nothing it learns reaches the live session,
 * and the live session's state never leaks into it.
 *
 * What comes out is the legacy shape the merger and the Raid Damage tables already speak - Fight lists and heal records - built by the
 * same projection the main window uses (FightProjection / FightSummarySource), so a source's numbers are the numbers that player would
 * see opening their own log.
 *
 * Sources are independent, so callers may load several at once. Every thread touching a source's objects afterwards that needs the
 * source's registry or player (classification, class lookups) must bind its lane: ParseLane.BindCurrentThread(source.Lane).
 */
internal sealed class RaidSource
{
  /// <summary>The player whose log this is.</summary>
  public string Player { get; init; }

  /// <summary>The lane the source was parsed on; bind it to read the source's registry or local player.</summary>
  public ParseLane Lane { get; init; }

  /// <summary>Fights in the legacy shape, in time order, with the damage the source's player could see.</summary>
  public List<Fight> Fights { get; init; } = [];

  /// <summary>Every heal the source saw, with its log time.</summary>
  public List<(double Time, HealRecord Record)> Heals { get; init; } = [];

  /// <summary>Lines handed to the parser (those past the 28-character header with a parseable date).</summary>
  public long Lines { get; init; }

  /// <summary>First and last timestamps of the lines read (dotnet-epoch seconds); NaN for an empty source.</summary>
  public double FirstTime { get; init; } = double.NaN;
  public double LastTime { get; init; } = double.NaN;

  /// <summary>The source's registry, for class lookups.</summary>
  public PlayerRegistry Registry => Lane.Registry;
}

internal static class RaidSourceLoader
{
  private const int BatchSize = 5000;

  // Chat is the one side channel the capture wants (pet "My leader is X" evidence); archive and trigger hooks do nothing here.
  private sealed class CaptureSinks(CombatCapture capture) : IChatSink, ITriggerHook
  {
    public void Init()
    {
    }

    public void Add(ChatType chat) => capture.HandleChat(chat);

    public void CheckQuickShare(ChatType chat, string action, double beginTime)
    {
    }
  }

  /// <summary>
  /// Parses one player's log (one or several files / zip entries, appended in order) into a <see cref="RaidSource"/>.
  /// Blocking; run it on a worker thread. <paramref name="totalBytes"/> sizes the fact arrays and may be 0.
  /// </summary>
  internal static RaidSource Load(string player, IEnumerable<Func<Stream>> openers, long totalBytes = 0)
  {
    ArgumentException.ThrowIfNullOrEmpty(player);
    ArgumentNullException.ThrowIfNull(openers);

    var lane = new ParseLane
    {
      Isolated = true,
      LocalPlayer = player,
      Registry = PlayerRegistry.CreateIsolated(),
      Records = RecordsStore.CreateIsolated(),
      CastTracker = new SpellCastTracker(),
      Adps = new AdpsTracker()
    };

    // The caller's thread reads the file and runs classification, so it is bound for the whole load; LogProcessor binds the same
    // lane on its consumer task for the parse.
    var prior = ParseLane.BindCurrentThread(lane);
    try
    {
      var facts = new DamageFactTable(totalBytes > 0 ? FactCapacity.DamageForBytes(totalBytes) : 100_000);
      var heals = new HealFactTable(facts, totalBytes > 0 ? FactCapacity.HealForBytes(totalBytes) : 0);
      var timeline = new EntityTimeline();
      var capture = new CombatCapture(facts, heals, lane);
      capture.Start();

      long lines = 0;
      var firstTs = double.NaN;
      var lastTs = double.NaN;
      try
      {
        var sinks = new CaptureSinks(capture);
        using var items = new BlockingCollection<LogReaderItem[]>(new ConcurrentQueue<LogReaderItem[]>(), 20);
        using var processor = new LogProcessor(sinks, sinks, lane);
        processor.LinkTo(items);

        var batch = new List<LogReaderItem>(BatchSize);
        foreach (var open in openers)
        {
          using var stream = open();
          using var reader = new StreamReader(stream);
          string line;
          while ((line = reader.ReadLine()) != null)
          {
            // The same gate LogReader.HandleLine applies: nothing shorter than the header, nothing without a date.
            if (line.Length <= 28)
            {
              continue;
            }

            var dt = DateUtil.ParseStandardDate(line);
            if (dt == DateTime.MinValue)
            {
              continue;
            }

            var ts = DateUtil.ToDotNetSeconds(dt);
            if (double.IsNaN(firstTs))
            {
              firstTs = ts;
            }

            lastTs = ts;
            lines++;
            batch.Add(new LogReaderItem(line, ts, false));
            if (batch.Count >= BatchSize)
            {
              items.Add(batch.ToArray());
              batch.Clear();
            }
          }
        }

        if (batch.Count > 0)
        {
          items.Add(batch.ToArray());
        }

        items.CompleteAdding();

        // Full drain before dispose, or the tail of the stream is dropped; the cap scales with the amount of text.
        var drainCap = TimeSpan.FromSeconds(Math.Max(60, totalBytes / (1024.0 * 1024) * 2));
        try
        {
          if (!processor.Completion.Wait(drainCap))
          {
            throw new TimeoutException($"the parse of {player}'s log did not drain within {drainCap.TotalSeconds:F0}s");
          }
        }
        catch (AggregateException ae) when (ae.InnerException is not TimeoutException)
        {
          throw ae.InnerException ?? ae;
        }
      }
      finally
      {
        capture.Stop();
      }

      // Identity evidence for the rules, then the rules, then the same projection the main window runs.
      RegistrySeed.Apply(timeline, facts, firstTs, lastTs);
      ClassificationRules.Apply(facts, timeline);

      var index = new FightFactIndex();
      var rows = FightProjection.Build(facts, timeline, index.OnFact);
      Sectionizer.StampGroupIds(rows);

      List<Fight> fights;
      List<(double, HealRecord)> healRecords;
      using (facts.RetainDecoded())
      using (heals.RetainDecoded())
      {
        var input = FightSummarySource.Build(rows, index, facts);
        fights = [.. input.Fights];
        foreach (var fight in fights)
        {
          FightMerger.FillPlayerTotals(fight);
        }

        healRecords = HealSummarySource.Materialize(heals, null);
      }

      return new RaidSource
      {
        Player = player,
        Lane = lane,
        Fights = fights,
        Heals = [.. healRecords.Select(h => (h.Item1, h.Item2))],
        Lines = lines,
        FirstTime = firstTs,
        LastTime = lastTs
      };
    }
    finally
    {
      ParseLane.BindCurrentThread(prior);
    }
  }

  /// <summary>Convenience for log files on disk.</summary>
  internal static RaidSource LoadFiles(string player, IReadOnlyList<string> paths)
  {
    long bytes = 0;
    foreach (var path in paths)
    {
      bytes += new FileInfo(path).Length;
    }

    return Load(player, paths.Select(path => (Func<Stream>)(() => new FileStream(path, FileMode.Open, FileAccess.Read,
      FileShare.ReadWrite | FileShare.Delete))), bytes);
  }
}

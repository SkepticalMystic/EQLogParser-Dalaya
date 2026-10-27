using log4net;
using System;
using System.Reflection;

namespace EQLogParser
{
  internal class HealingLineParser
  {
    private static readonly ILog Log = LogManager.GetLogger(MethodBase.GetCurrentMethod()?.DeclaringType);

    /* Mirrors DamageLineParser.EventsDamageProcessed so the FCT feed (and anything else) can
     * consume heals without re-parsing. Fires on the log reader thread, replay and live alike — on the lane that
     * parsed the line; this static event is the forwarder onto the Main lane every session subscriber uses. */
    public static event Action<HealProcessedEvent> EventsHealProcessed
    {
      add => ParseLane.Subscribe(ref ParseLane.Main.HealProcessed, value);
      remove => ParseLane.Unsubscribe(ref ParseLane.Main.HealProcessed, value);
    }

    private HealingLineParser()
    {

    }

    /*
     * Dalaya: exceptional-heal crit pairing. Dalaya announces a critical heal on a line of its own, in two forms:
     *   Form B (third-person, with amount):  "<Healer> performs an exceptional heal! (N)"
     *     Precedes direct-cast heals like "You healed X for N damage." Pairs by healer name + exact amount within a 1 s
     *     window, in EITHER order: the announcement can arrive before or after the heal line within the same log second.
     *   Form A (first-person, no amount):    "You perform an exceptional heal!"
     *     Precedes HoT-tick heals like "Your <Spell> healed X for N damage." Nothing to match on; the implied healer is
     *     always the local player, so it FIFO-pairs to the NEXT self-cast heal inside the window (forward only).
     * Both set the Crit bit on the paired heal. An unpaired announcement is discarded — a phantom heal record for an
     * unobservable crit would inflate totals (same rule as DamageLineParser's crit announcements).
     *
     * A heal is handed over the moment it is parsed (the fact tables take their rows in arrival order), so an announcement that
     * arrives AFTER its heal cannot be applied by editing the record later. The parser reads ahead instead: LogProcessor puts the
     * batch being parsed on the lane (LookAheadBatch / LookAheadIndex), and a heal looks at the lines that follow it for its own
     * announcement before it is emitted. An announcement found that way is remembered (ConsumedExceptionals) so that, when its
     * line is reached, it is recognised as used and does not wait for a second heal. A pair split across a batch boundary
     * (~5,000 lines) is left unmarked, exactly like an unobservable crit.
     */
    private const string ExceptionalHealMarker = " performs an exceptional heal! (";
    private const string FirstPersonExceptionalMarker = "You perform an exceptional heal!";
    private const double ExceptionalPairWindowSeconds = 1.0;
    private const int LookAheadLines = 200;

    internal readonly record struct PendingExceptional(double Time, string Healer, long Amount);

    public static bool Process(LineData lineData)
    {
      var action = lineData.Action;
      try
      {
        var lane = ParseLane.Current;

        int index;
        if (action.Length >= 23 && (index = action.LastIndexOf(" healed ", action.Length, StringComparison.Ordinal)) > -1 &&
          HandleHealed(action, index, lineData.BeginTime) is { } record)
        {
          PairWithAnnouncements(lane, record, lineData.BeginTime);

          /*
           * A heal spent on somebody's summoned eye is the same non-event as a hit on it: the summon takes one blow
           * and dies, and the raid's answer to it is a wasted click, not healing. Legacy already refused the damage
           * side (DamageLineParser.InIgnoreList) and this refuses the heal side, in the parser rather than in a
           * viewer, because dropping it later would still intern the eye's name — and an ignored name that reaches
           * the engine's pool sits in the identity list as a permanent Unknown for a thing the pipeline has already
           * decided not to count. The line is still a heal line: handled, just not stored (R19,
           * ClassificationRules.EyeSummonOwnerInName).
           */
          if (ClassificationRules.EyeSummonOwnerInName(record.Healed) is null)
          {
            /*
             * No copy goes to RecordsStore any more. This record's permanent home is the capture's heal fact table
             * (the tap beside this method appends the row), and HealRecordSource hands records back out of those rows
             * to the two surfaces that used to read a live object list — measured at 766,713 HealRecord / 29.25 MB
             * retained for the whole length of a session, on data already stored in 32-byte rows. The record itself
             * stays allocated here because the FCT overlay and EventsHealProcessed want it NOW; it simply stops being
             * remembered (docs/DesignNotes.md → "Where a large capture's bytes actually are").
             */

            // hoisted so the event object is not built per heal when nothing is listening (FCT off)
            var healHandler = lane.HealProcessed;
            if (healHandler is not null)
            {
              healHandler(new HealProcessedEvent { Record = record, BeginTime = lineData.BeginTime, IsMonitor = lineData.IsMonitor });
            }
          }

          return true;
        }

        if (action.Length >= ExceptionalHealMarker.Length + 3 && action[^1] == ')'
            && (index = action.IndexOf(ExceptionalHealMarker, StringComparison.Ordinal)) > 0)
        {
          // Form B: no record of its own; it only marks a paired heal. Consumed here so the chain stops.
          TryPairExceptional(lane, action, index, lineData.BeginTime);
          return true;
        }

        if (action == FirstPersonExceptionalMarker)
        {
          // Form A: buffered for forward pairing to the next self-cast heal.
          TrimPendingFirstPersonCrits(lane, lineData.BeginTime);
          lane.PendingFirstPersonCrits.Add(lineData.BeginTime);
          return true;
        }
      }
      catch (Exception ex) when (ex is ArgumentNullException or NullReferenceException or ArgumentOutOfRangeException or ArgumentException)
      {
        /*
         * The same four shapes this method has always swallowed, in one guard so the voice-cap below has somewhere to live: anything else still
         * escapes, and a per-line fault speaks once with the line that threw rather than once per line (RepeatCap).
         */
        if (RepeatCap.SpeaksOnce($"heal.Process {ex.GetType().Name}"))
        {
          Log.Error($"heal line parse failed (this failure repeats silently): {ex} | line: {RepeatCap.Clip(lineData.Action)}");
        }
      }

      return false;
    }

    // A just-parsed heal against announcements: those that arrived first (Form B by healer + exact amount, Form A FIFO for the
    // local player's own heals) and those that follow it in the same batch (Form B only).
    private static void PairWithAnnouncements(ParseLane lane, HealRecord record, double beginTime)
    {
      TrimPendingExceptionals(lane, beginTime);
      var pending = lane.PendingExceptionals;
      for (var i = 0; i < pending.Count; i++)
      {
        if (pending[i].Amount == record.Total && string.Equals(pending[i].Healer, record.Healer, StringComparison.Ordinal))
        {
          record.ModifiersMask = ApplyCrit(record.ModifiersMask);
          pending.RemoveAt(i);
          break;
        }
      }

      // PlayerName check: the announcement was for the local player, so it must not land on a third party's heal.
      TrimPendingFirstPersonCrits(lane, beginTime);
      if (lane.PendingFirstPersonCrits.Count > 0 && !string.IsNullOrEmpty(ConfigUtil.PlayerName)
          && string.Equals(record.Healer, ConfigUtil.PlayerName, StringComparison.Ordinal))
      {
        record.ModifiersMask = ApplyCrit(record.ModifiersMask);
        lane.PendingFirstPersonCrits.RemoveAt(0);
      }

      if (!HasCrit(record.ModifiersMask))
      {
        MarkFromLookAhead(lane, record, beginTime);
      }
    }

    // The announcement for a heal that is not yet marked can only be one of the lines right behind it, inside the window.
    private static void MarkFromLookAhead(ParseLane lane, HealRecord record, double beginTime)
    {
      var batch = lane.LookAheadBatch;
      if (batch is null)
      {
        return;
      }

      var limit = Math.Min(batch.Length, lane.LookAheadIndex + 1 + LookAheadLines);
      for (var j = lane.LookAheadIndex + 1; j < limit; j++)
      {
        var item = batch[j];
        if (item.Ts - beginTime > ExceptionalPairWindowSeconds)
        {
          break;
        }

        // Same prefix LogProcessor slices off (line[27..]); the announcement ends in ')'.
        var line = item.Line;
        if (line.Length <= 27 + ExceptionalHealMarker.Length || line[^1] != ')')
        {
          continue;
        }

        var text = line.AsSpan(27);
        var marker = text.IndexOf(ExceptionalHealMarker.AsSpan(), StringComparison.Ordinal);
        if (marker < 2 || marker > 64)
        {
          continue;
        }

        var amountStart = marker + ExceptionalHealMarker.Length;
        if (text.Length - 1 <= amountStart || TextUtils.ParseAmount(text.Slice(amountStart, text.Length - 1 - amountStart)) != record.Total
            || !text[..marker].SequenceEqual(record.Healer.AsSpan()))
        {
          continue;
        }

        record.ModifiersMask = ApplyCrit(record.ModifiersMask);
        lane.ConsumedExceptionals.Add(new PendingExceptional(item.Ts, record.Healer, record.Total));
        return;
      }
    }

    // "<Healer> performs an exceptional heal! (N)": already used by the heal in front of it (found by look-ahead), or stashed for
    // the heal line that follows. (0) means no crit on that cast.
    private static void TryPairExceptional(ParseLane lane, string action, int markerIndex, double beginTime)
    {
      if (markerIndex < 2 || markerIndex > 64)
      {
        return;
      }

      var amountStart = markerIndex + ExceptionalHealMarker.Length;
      var closeParen = action.Length - 1;
      if (closeParen <= amountStart)
      {
        return;
      }

      var amount = TextUtils.ParseAmount(action.AsSpan(amountStart, closeParen - amountStart));
      if (amount <= 0)
      {
        return;
      }

      var healer = action[..markerIndex];

      var consumed = lane.ConsumedExceptionals;
      while (consumed.Count > 0 && beginTime - consumed[0].Time > ExceptionalPairWindowSeconds)
      {
        consumed.RemoveAt(0);
      }

      for (var i = 0; i < consumed.Count; i++)
      {
        if (consumed[i].Amount == amount && string.Equals(consumed[i].Healer, healer, StringComparison.Ordinal))
        {
          consumed.RemoveAt(i);
          return;
        }
      }

      // Forward: stash until the matching heal line arrives. If it never does (unobservable third-party heal) the entry
      // ages out in TrimPendingExceptionals.
      TrimPendingExceptionals(lane, beginTime);
      lane.PendingExceptionals.Add(new PendingExceptional(beginTime, StringCache.GetOrAdd(healer), amount));
    }

    private static void TrimPendingExceptionals(ParseLane lane, double now)
    {
      var pending = lane.PendingExceptionals;
      while (pending.Count > 0 && now - pending[0].Time > ExceptionalPairWindowSeconds)
      {
        pending.RemoveAt(0);
      }
    }

    private static void TrimPendingFirstPersonCrits(ParseLane lane, double now)
    {
      var pending = lane.PendingFirstPersonCrits;
      while (pending.Count > 0 && now - pending[0] > ExceptionalPairWindowSeconds)
      {
        pending.RemoveAt(0);
      }
    }

    private static bool HasCrit(short mask) => mask > 0 && (mask & LineModifiersParser.Crit) == LineModifiersParser.Crit;

    private static short ApplyCrit(short mask) => mask < 0 ? LineModifiersParser.Crit : (short)(mask | LineModifiersParser.Crit);

    // Test hook: clear the pairing state of the current lane between tests.
    internal static void ResetParseState()
    {
      var lane = ParseLane.Current;
      lane.PendingExceptionals.Clear();
      lane.ConsumedExceptionals.Clear();
      lane.PendingFirstPersonCrits.Clear();
      lane.LookAheadBatch = null;
    }

    // Test entry point: parse one action line the way Process does — name resolution and crit pairing included — but hand
    // nothing to subscribers. Returns the heal record, or null for announcements, which have no record of their own.
    internal static HealRecord ParseLine(string action, double beginTime = 0d)
    {
      if (string.IsNullOrEmpty(action) || action.Length < 23)
      {
        return null;
      }

      var lane = ParseLane.Current;
      var index = action.LastIndexOf(" healed ", action.Length, StringComparison.Ordinal);
      if (index > -1)
      {
        if (HandleHealed(action, index, beginTime) is not { } record)
        {
          return null;
        }

        PairWithAnnouncements(lane, record, beginTime);
        return record;
      }

      var markerIndex = action.IndexOf(ExceptionalHealMarker, StringComparison.Ordinal);
      if (markerIndex > 0 && action[^1] == ')')
      {
        TryPairExceptional(lane, action, markerIndex, beginTime);
        return null;
      }

      if (action == FirstPersonExceptionalMarker)
      {
        TrimPendingFirstPersonCrits(lane, beginTime);
        lane.PendingFirstPersonCrits.Add(beginTime);
      }

      return null;
    }

    /*
     * Whether the character at `index` is the end of a SENTENCE, i.e. whether the healer's name starts right after
     * it. The client glues two sentences onto one log line ("Your ward heals you as it breaks! You healed Niktaza
     * for 8970 (86306) hit points by Healing Ward.", "Rowanoak is soothed by Brell's Soothing Wave. Farzi healed
     * Rowanoak for 524 …"), so a period or bang before the last word means "the actor begins here" - and EQ person
     * names are single tokens, which is why taking that last word has always worked for them.
     *
     * A spell's RANK formulation is not a sentence end. The client writes `Bastion of Divinity Rk. II healed Xxuro
     * over time for 6670 hit points by Bastion of Divinity Effect II.` with the SPELL as subject and nobody named, and
     * the old test read the period of "Rk." as a sentence end: it took the word after it and minted a healer called
     * "II" (measured on eqlog_Kizant_xegony-2.txt: 8 such lines, names "II" and "III", both landing in the identity
     * list as permanent Unknown rows - the only way a rank fragment can be born anywhere in this parser, since no
     * other branch takes a name from after a period). With the marker recognised the subject is what it always was,
     * not a person, and the line is dropped exactly like its rank-free sibling "Bastion of Divinity healed Xxuro over
     * time for 6670 hit points by Bastion of Divinity Effect.", which has no healer and has never been stored.
     * Resurrecting caster-less heals onto the spell's own name is a separate decision (it would move the healing
     * board); what this refuses is inventing a fighter out of a roman numeral.
     */
    private static bool IsSentenceEnd(string test, int index) =>
      test[index] == '!' || (test[index] == '.' &&
        !(index >= 2 && char.ToUpperInvariant(test[index - 2]) == 'R' && char.ToUpperInvariant(test[index - 1]) == 'K'));

    /*
     * The actor named at the head of a heal sentence, with the two things that are not part of a name taken off:
     * an active perfect auxiliary (`The gods have` -> `The gods`) and any passive shape, which has no actor in it at
     * all (`Foob is healed by a reflected flame.` - the subject is the patient, so this answers empty and the line
     * stays dropped the way it always was).
     */
    internal static string SubjectActor(string subject)
    {
      var s = subject.Trim();
      if (s.Length == 0)
      {
        return "";
      }

      var lastSpace = s.LastIndexOf(' ');
      if (lastSpace <= 0 || lastSpace >= s.Length - 1)
      {
        return IsPassiveAuxiliary(s) ? "" : s;
      }

      var tail = s[(lastSpace + 1)..];
      if (IsPassiveAuxiliary(tail))
      {
        return "";
      }

      return tail is "has" or "have" or "had" ? s[..lastSpace].Trim() : s;
    }

    private static bool IsPassiveAuxiliary(string word) =>
      word.Equals("is", StringComparison.OrdinalIgnoreCase)
      || word.Equals("are", StringComparison.OrdinalIgnoreCase)
      || word.Equals("was", StringComparison.OrdinalIgnoreCase)
      || word.Equals("were", StringComparison.OrdinalIgnoreCase)
      || word.Equals("be", StringComparison.OrdinalIgnoreCase)
      || word.Equals("been", StringComparison.OrdinalIgnoreCase)
      || word.Equals("am", StringComparison.OrdinalIgnoreCase);

    /*
     * Whether the subject of a heal line is the SPELL rather than a fighter: `Bastion of Divinity healed Xxuro over
     * time for 6670 hit points by Bastion of Divinity Effect.` - the "by" clause names the same thing the subject
     * does, which is how a cast-less line tells itself apart from `a killer moth healed Shmid … by Divine
     * Interstition Rk. III.`. A rank tail (`Rk. II`) is not part of the name for this comparison, because the shape
     * arrives both with and without it (see IsSentenceEnd). This is what keeps the standing law - nobody is named on
     * a cast-less heal, so nothing is stored - while the multi-word subject fallback runs.
     */
    internal static bool IsSubjectIsSpell(string subject, string spell)
    {
      if (string.IsNullOrEmpty(spell))
      {
        return false;
      }

      var s = subject.Trim();
      var rank = s.LastIndexOf(" Rk.", StringComparison.OrdinalIgnoreCase);
      if (rank > 0)
      {
        s = s[..rank].Trim();
      }

      return s.Length >= 3 && spell.StartsWith(s, StringComparison.OrdinalIgnoreCase);
    }

    private static HealRecord HandleHealed(string part, int optional, double beginTime)
    {
      // [Sun Feb 24 21:00:58 2019] Foob's promised interposition is fulfilled Foob healed himself for 44238 hit points by Promised Interposition Heal V. (Lucky Critical)
      // [Sun Feb 24 21:01:01 2019] Rowanoak is soothed by Brell's Soothing Wave. Farzi healed Rowanoak for 524 hit points by Brell's Sacred Soothing Wave.
      // [Sun Feb 24 21:00:52 2019] Kuvani healed Tolzol over time for 11000 hit points by Spirit of the Wood XXXIV.
      // [Sun Feb 24 21:00:52 2019] Kuvani healed Foob over time for 9409 (11000) hit points by Spirit of the Wood XXXIV.
      // [Sun Feb 24 21:00:58 2019] Fllint healed Foob for 11820 hit points by Blessing of the Ancients III.
      // [Sun Feb 24 21:01:00 2019] Tolzol healed itself for 548 hit points.
      // [Sun Feb 24 21:01:01 2019] Piemastaj`s pet has been healed for 15000 hit points by Enhanced Theft of Essence Effect X.
      // [Sun Feb 24 23:30:51 2019] Piemastaj`s pet glows with holy light. Findawenye healed Piemastaj`s pet for 2823 (78079) hit points by Mending Splash Rk. III. (Critical)
      // [Mon Feb 18 21:21:12 2019] Nylenne has been healed over time for 8211 hit points by Roar of the Lion 6.
      // [Mon Feb 18 21:20:39 2019] You have been healed over time for 1063 (8211) hit points by Roar of the Lion 6.
      // [Mon Feb 18 21:17:35 2019] Snowzz healed Malkatar over time for 8211 hit points by Roar of the Lion 6.
      // [Wed Nov 06 14:19:54 2019] Your ward heals you as it breaks! You healed Niktaza for 8970 (86306) hit points by Healing Ward. (Critical)

      HealRecord record = null;
      var test = part[..optional];
      // Proc text can precede a multi-word actor. A rank's dot is not a sentence boundary.
      for (var i = test.Length - 2; i >= 0; i--)
      {
        if (!char.IsWhiteSpace(test[i + 1]) || !IsSentenceEnd(test, i)) continue;
        test = test[(i + 1)..].TrimStart();
        break;
      }

      var done = false;
      var healer = "";
      var subjectFallback = false;   // the whole subject needs the cast-less spell guard
      var healed = "";
      string spell = null;
      string subType = null;
      var type = Labels.Heal;
      /*
       * Both amounts are magnitudes on the 48-bit domain: -1 is "no number printed" (the line is refused), and a landed
       * amount of 0 with no paren is a claim nothing was asked for. The sign ruling below stays the only place a minus
       * is interpreted. docs/DesignNotes.md → "Amount widths measured across 44 million hits".
       */
      var heal = -1L;
      long overHeal = 0L;

      var previous = test.Length >= 2 ? test.LastIndexOf(' ', test.Length - 2) : -1;
      if (previous > -1)
      {
        if (test.IndexOf("are ", previous + 1, StringComparison.Ordinal) > -1)
        {
          done = true;
        }
        else if ((previous - 1 >= 0 && IsSentenceEnd(test, previous - 1)) || (previous - 9 > 0 &&
          test.IndexOf("fulfilled", previous - 9, StringComparison.Ordinal) > -1))
        {
          healer = test[(previous + 1)..];
        }
        else if (previous - 4 >= 0 && test.IndexOf("has been", previous - 3, StringComparison.Ordinal) > -1)
        {
          healed = test[..(previous - 4)];

          if (part.Length > optional + 17 && part.IndexOf("over time", optional + 8, 9, StringComparison.Ordinal) > -1)
          {
            type = Labels.Hot;
          }
        }
        else if (previous >= 0 && test.IndexOf("has", previous, StringComparison.Ordinal) > -1)
        {
          healer = test[..previous];
          type = Labels.Heal;
          subType = Labels.Heal;
        }
        else if (previous - 5 >= 0 && test.IndexOf("have been", previous - 4, StringComparison.Ordinal) > -1)
        {
          healed = test[..(previous - 5)];

          if (part.Length > optional + 17 && part.IndexOf("over time", optional + 8, 9, StringComparison.Ordinal) > -1)
          {
            type = Labels.Hot;
          }
        }
        else
        {
          var wardIndex = test.IndexOf("`s ward", StringComparison.OrdinalIgnoreCase);
          if (wardIndex > 0)
          {
            // assign owner of ward as healer
            healer = test[..wardIndex];
          }
          // Dalaya: "Your <Spell> healed <Target> for N damage." — the spell name lives in the prefix rather than after
          // " by " at the end. Must stay ahead of the subject fallback below (which would take "Your <Spell>" as a
          // multi-word actor) and doesn't collide with live-EQ "Your ward heals you as it breaks! You", which the
          // sentence-end test above already resolves.
          else if (test.StartsWith("Your ", StringComparison.Ordinal) && test.Length > 5)
          {
            healer = "You";
            spell = test[5..];
          }
          else if ((healer = SubjectActor(test)) != string.Empty)
          {
            subjectFallback = true;

            /*
             * A multi-word subject is the actor: `a killer moth healed Shmid for 852000 hit points by Divine
             * Interstition Rk. III.` and `Tallongast, The Egg healed Foob …` name their healer in full, and this
             * branch used to leave `healer` empty, so the IsNullOrEmpty guard below dropped the row - 2,297 lines /
             * 16.5 M healing, plus 29,660 lines / 52.1 M of pet self-heals (`Jazrakhan`s pet healed itself for 6109
             * hit points by Mark of the Righteous XIV Rk. III.`), measured on one real capture. The owner of a pet
             * is NOT the healer of a Mark of the Righteous tick: it is a reverse damage shield riding on the pet, and
             * the pet is the thing that healed itself (operator ruling). An item ward is the opposite case and keeps
             * folding to the player who dropped it, which is why the ward branch runs first.
             *
             * Three shapes must NOT get a healer from this:
             *   - a PASSIVE line (`Foob is healed by a reflected flame.`): the subject is the patient. An auxiliary
             *     in the subject is the tell; the "has been"/"have been"/"are" branches above own the passives they
             *     recognise and this refuses the rest of that family.
             *   - the active perfect (`The gods have healed Shmid for 852000 points of damage.`): the auxiliary is
             *     not part of the name, so strip it.
             *   - a CAST-LESS heal whose subject is the SPELL (`Bastion of Divinity healed Xxuro over time for 6670
             *     hit points by Bastion of Divinity Effect.`): see IsSubjectIsSpell. The standing law there is that
             *     nobody is named, and putting the spell on the healer seat would move the healing board.
             */
          }
        }
      }
      else
      {
        healer = test;
      }

      if (!done)
      {
        var amountIndex = -1;
        if (healed.Length == 0)
        {
          var afterHealed = optional + 8;
          var forIndex = part.IndexOf(" for ", afterHealed, StringComparison.Ordinal);

          if (forIndex > 1)
          {
            if (forIndex - 9 >= 0 && part.IndexOf("over time", forIndex - 9, StringComparison.Ordinal) > -1)
            {
              type = Labels.Hot;
              healed = part.Substring(afterHealed, forIndex - afterHealed - 10);
            }
            else
            {
              healed = part[afterHealed..forIndex];
            }

            amountIndex = forIndex + 5;
          }
        }
        else
        {
          if (type == Labels.Heal)
          {
            amountIndex = optional + 12;
          }
          else if (type == Labels.Hot)
          {
            amountIndex = optional + 22;
          }
        }

        if (amountIndex > -1)
        {
          var amountEnd = part.IndexOf(' ', amountIndex);
          if (amountEnd > -1)
          {
            var digits = part.AsSpan(amountIndex, amountEnd - amountIndex);

            /*
             * EQ prints some heal-over-time ticks NEGATIVE - `Tilwedarx healed Foob over time for -146133 (47344) hit
             * points by Abundant Healing LXIX.` - and the tick did not hurt anybody: the magnitude is what landed
             * (operator ruling; measured at 84 lines in one capture, all of them HOT). ParseAmount refuses the sign, so
             * before this the whole row was lost. HOT only: no other heal shape is known to print this way, and a
             * minus on a direct heal is a line this parser does not understand, which is worth more than a guess.
             */
            if (digits.Length > 1 && digits[0] == '-' && type == Labels.Hot)
            {
              digits = digits[1..];
            }

            var value = TextUtils.ParseAmount(digits);
            if (value >= 0L)
            {
              heal = value;
            }

            var overEnd = -1;
            if (part.Length > amountEnd + 1 && part[amountEnd + 1] == '(')
            {
              overEnd = part.IndexOf(')', amountEnd + 2);
              if (overEnd > -1)
              {
                var value2 = TextUtils.ParseAmount(part.AsSpan(amountEnd + 2, overEnd - amountEnd - 2));
                if (value2 >= 0L)
                {
                  overHeal = value2;
                }
              }
            }

            var rest = overEnd > -1 ? overEnd : amountEnd;
            var byIndex = part.IndexOf(" by ", rest, StringComparison.Ordinal);
            if (byIndex > -1)
            {
              var periodIndex = part.LastIndexOf('.');
              if (periodIndex > -1 && periodIndex - byIndex - 4 > 0)
              {
                spell = part.Substring(byIndex + 4, periodIndex - byIndex - 4);
              }
            }
          }
        }

        // verify heal actually parsed (a landed amount the 48-bit domain cannot carry reads as -1 and is refused here,
        // so no row, board or cell ever sees a wrapped or clamped number)
        if (heal < 0L)
          return null;

        if (string.IsNullOrEmpty(healed))
          return null;

        // fix healer
        if (string.IsNullOrEmpty(healer) && spell?.StartsWith("Theft of Essence", StringComparison.OrdinalIgnoreCase) is true)
        {
          healer = Labels.Unk;
        }

        /*
         * A spell subject is not a person: drop the cast-less line, per IsSubjectIsSpell. This applies to the fallback
         * only, so every shape the branch chain used to name (the "has" branch, and the `… by Theft of Essence …`
         * filler below) keeps the answer it has always given.
         */
        if (subjectFallback && IsSubjectIsSpell(test, spell))
        {
          return null;
        }

        // verify healer parsed properly
        if (string.IsNullOrEmpty(healer) || healer.Length > 64)
          return null;

        healer = ParserUtil.ReplacePlayer(healer, ConfigUtil.PlayerName, healed);
        healed = ParserUtil.ReplacePlayer(healed, ConfigUtil.PlayerName, healer);

        // check for pets
        var possessive = healed.IndexOf("`s ", StringComparison.Ordinal);
        if (possessive > -1 && IdentityLookup.IsNameOfOurPerson(healed[..possessive]))
        {
          PlayerRegistry.Instance.AddVerifiedPet(healed);
        }

        // found a bst/mag/nec pet
        if (spell?.StartsWith("Mend Companion", StringComparison.OrdinalIgnoreCase) is true ||
          spell?.StartsWith("Warder's Shielding", StringComparison.OrdinalIgnoreCase) is true ||
          spell?.StartsWith("Might of the Wild Spirits", StringComparison.OrdinalIgnoreCase) is true)
        {
          if (PlayerRegistry.IsPossiblePlayerName(healer))
          {
            PlayerRegistry.Instance.AddVerifiedPlayer(healer, beginTime);
            PlayerRegistry.Instance.AddPetToPlayer(healed, healer);
          }
        }

        // fix subtype
        if (subType == null)
        {
          subType = string.IsNullOrEmpty(spell) ? Labels.SelfHeal : StringCache.GetOrAdd(spell);
        }

        // Dalaya HoT reclassification. Live-EQ heal lines carry "over time" in the line text and are classified to
        // Labels.Hot above. Dalaya's "Your <Spell> healed <Target> for N damage." format carries no such marker, so we look
        // up the spell and reclassify if any spells.txt entry under that name is a duration heal. GetHotSpellByName
        // specifically handles dual-entry autocast spells (e.g., Relic: Sihala's Empathy 1076 + 7591) where the level-255
        // recourse holds the HoT signal — see EQDataStore.GetHotSpellByName.
        if (type == Labels.Heal && !string.IsNullOrEmpty(spell) && EQDataStore.Instance.GetHotSpellByName(spell) != null)
        {
          type = Labels.Hot;
        }

        record = new HealRecord
        {
          Total = heal,
          OverTotal = overHeal,
          Healer = StringCache.GetOrAdd(healer),
          Healed = StringCache.GetOrAdd(healed),
          // no GetOrAdd: a label is one of two words the table already holds, and there is nothing to share
          Type = type,
          ModifiersMask = -1,
          SubType = subType
        };

        if (part[^1] == ')')
        {
          // using 4 here since the shortest modifier should at least be 3 even in the future. probably.
          var firstParen = part.LastIndexOf('(', part.Length - 4);
          if (firstParen > -1)
          {
            // The paren text rides in as a span of the line it came from: this substring was one allocation per
            // modifier-bearing heal line for no reason but a signature (measured together with a redundant second
            // SubjectActor call, removed in the same pass: −16.2 MB per capture).
            record.ModifiersMask = LineModifiersParser.ParseHeal(record.Healer,
              part.AsSpan(firstParen + 1, part.Length - 1 - firstParen - 1), beginTime);
          }
        }
      }

      return record;
    }
  }
}

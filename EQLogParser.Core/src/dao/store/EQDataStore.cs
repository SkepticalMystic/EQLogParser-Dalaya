using log4net;
using System.Collections.Concurrent;
using System.Collections.Frozen;
using System.Globalization;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace EQLogParser
{

  internal interface IEQDataStore
  {
    SpellData GetDamagingSpellByName(string name);
    SpellData GetSpellByName(string name);
    SpellData GetHotSpellByName(string name);
    bool IsOldSpell(string name);
    string AbbreviateSpellName(string spell);
    SpellData GetSpellByAbbrv(string abbrv);
    // Returns true when the spell fires an instant damage hit on landing — either a
    // pure nuke (Duration == 0) or a DoT with an SPA 79 initial-hit slot (base1 < 0).
    // Used by SpellCastTracker to avoid queuing pure DoTs whose proc-like procs could
    // be mistakenly attributed to the spell rather than to a melee/bracer proc.
    bool SpellHasInstantDamage(SpellData spell);
  }

  internal partial class EQDataStore : IEQDataStore, ILifecycle
  {
    private static readonly ILog Log = LogManager.GetLogger(MethodBase.GetCurrentMethod()?.DeclaringType);

    private static int SpellDurationCompare(SpellData a, SpellData b)
    {
      if (ReferenceEquals(a, b))
      {
        return 0;
      }

      if (a is null)
      {
        return 1;
      }

      if (b is null)
      {
        return -1;
      }

      var result = b.Duration.CompareTo(a.Duration);

      if (result == 0)
      {
        var aHasId = int.TryParse(a.Id, out var aInt);
        var bHasId = int.TryParse(b.Id, out var bInt);

        if (aHasId && bHasId)
        {
          result = bInt.CompareTo(aInt);
        }
        else if (aHasId && !bHasId)
        {
          result = -1;
        }
        else if (!aHasId && bHasId)
        {
          result = 1;
        }
        else
        {
          result = string.Compare(a.Id, b.Id, StringComparison.Ordinal);
        }
      }

      return result;
    }

    // Class-safe spells the generic single-mask rule cannot see (docs/DesignNotes.md → "A versioned class-spell family claims its caster"). The Bard spires I-III carry class mask 0 in spells.txt and would fall through;
    // older-era seed epic names are not in the current data file at all but stay curated because
    // they are certain from spell identity whenever a data version carries them. "Spear of Pain"
    // is deliberately NOT here: the current file maps it mask=Shd and that mapping stands.
    // Must stay declared above Instance: its initializer constructs EQDataStore in .cctor and the
    // load path reads this table.
    private static readonly (string Spell, SpellClass Class)[] CuratedClassSpells =
    [
      ("Spire of the Minstrels I", SpellClass.Brd),
      ("Spire of the Minstrels II", SpellClass.Brd),
      ("Spire of the Minstrels III", SpellClass.Brd),
      ("Seed of Dru", SpellClass.Dru),
      ("Seed of Nurturing", SpellClass.Clr),
      ("Shiv of Hate", SpellClass.Shd)
    ];

    // Versioned single-class families (Catalog R4 tier 1): every rank of a family shares one class by
    // game design, and the log always carries the roman rank (`Boastful Bellow XLVII`). The raw masks
    // on these rows are not usable as identity evidence, so the name pattern decides - same reasoning
    // as the Spire block below. Census (eight captures, 2022-2026): 17,304 Boastful Bellow and 14,689
    // Boastful Conclusion lines with ZERO mob-shaped or possessive-pet casters; Frenzy/Paragon of Spirit
    // (incl. the Focused variants) likewise. Their TARGETS are raid members (Paragon healed the same
    // raiders who land melee procs), which is exactly why no target-side claim rides on these lines.
    internal static readonly (string Family, SpellClass Class)[] ClassSafeSpellFamilies =
    [
      ("Boastful Bellow", SpellClass.Brd),
      ("Boastful Conclusion", SpellClass.Brd),
      ("Frenzy of Spirit", SpellClass.Bst),
      ("Paragon of Spirit", SpellClass.Bst),
      ("Focused Paragon of Spirit", SpellClass.Bst),
      // The beastlord's OWN snare. NOT the pet's - see PetCastSpellFamilies; the roman-rank anchor is
      // what keeps this prefix from swallowing `Hobble of Spirits Snare VI`.
      ("Hobble of Spirits", SpellClass.Bst),
      // The berserker's sprint spell: 8 ranks in spells.txt, single-bit Ber mask on every one; the
      // log carries it as `Tolzol begins casting Tireless Sprint VIII.` (named raid casters only).
      ("Tireless Sprint", SpellClass.Ber),
      // The cleric's healing discipline (user-added 2026-10): 45 + 29 DB ranks, all single-bit Clr;
      // 601 `begins casting` lines by proper-noun healers (Trelania, Farzi, Lariiah), zero
      // article-shaped. Word order alone keeps the Focused row out of the plain family's prefix.
      ("Celestial Regeneration", SpellClass.Clr),
      ("Focused Celestial Regeneration", SpellClass.Clr),
      // The druid's healing AA (user-added 2026-10): 46 DB ranks (a complete I..XLVI run; a rank
      // beyond it stays silent by the gate), all single-bit Dru (32); every one of the 83 cast
      // lines names a proper noun (Tilwedarx, Tuona), zero possessive or article-shaped. The ~7.9k
      // heal lines naming the spell claim nothing, per the target rule.
      ("Spirit of the Wood", SpellClass.Dru),
      // The enchanter pair (user-added 2026-10): Gather Mana, 12 DB ranks all single-bit Enc(8192),
      // every one of the 45 `begins casting` lines a proper noun (Incogitable 27, Willmez,
      // Trystych...); Eldritch Rune, 44 DB ranks all single-bit Enc, 175 cast lines with zero
      // article-shaped casters (Sabrienah, Eilelyen, Erowydd...). Both claim the caster; targets of
      // any heal/detriments naming them claim nothing, per the standing target rule.
      ("Gather Mana", SpellClass.Enc),
      ("Eldritch Rune", SpellClass.Enc),
      // The druid's OTHER healing AA (user-added 2026-10): 33 DB ranks, all single-bit Dru; every
      // one of the 36 cast lines a proper noun - Tilwedarx and Tuona, who cast it, are the very
      // casters Spirit of the Wood proves druid, so the two families cross-check each other.
      ("Nature's Boon", SpellClass.Dru),
      // MULTI-BIT entries are identity-safe but class-AMBIGUOUS (Warrior OR Berserker): the rank
      // proves its caster is a player - these are AA-derived warcries, which mobs are not given -
      // while GetSpellClass deliberately stays null so no registry write coin-flips a class.
      ("Battle Leap Warcry", SpellClass.War | SpellClass.Ber),
      // The sibling jump spell, same War|Ber mask on all 13 ranks; 470 `begins casting` lines over
      // the corpus, casters Fllint/Tolzol/Rune/Shennron - proper-noun raid names, zero article-shaped.
      ("Battle Leap", SpellClass.War | SpellClass.Ber),
      // The ranger's overhaste AA (user-added 2026-11): 41 DB ranks, every one single-bit Rng(8); 428
      // `begins casting` lines over eleven captures (`Praxxis begins casting Guardian of the Forest XXXVIII.`),
      // casters Praxxis/Moldar/Lanedoraa/Laika/Tsiawd/Penuvien - whose own cast lines run 11-15k deep in Rng -
      // and zero article-shaped or possessive ones. The GROUP form is a second button of the same ability and
      // needs its OWN row: `Group Guardian of the Forest XVIII.` (261 lines, 21 DB ranks, all Rng) does not
      // start with the plain family's prefix, so word order keeps the two apart exactly as it keeps
      // `Focused Celestial Regeneration` out of `Celestial Regeneration`.
      ("Guardian of the Forest", SpellClass.Rng),
      ("Group Guardian of the Forest", SpellClass.Rng),
      // The paladin's AA heal (user-added 2026-11): 36 DB ranks, all single-bit Pal(4); 42 ranked cast lines
      // (Shmid 31 - a paladin's own file runs 32k Pal casts deep - Hacket, Abazzagorath, Tiseanu, Ozimandiasz,
      // Lasaman). It ALSO prints versionless (`Lay on Hands.`, 8 lines) and those claim nothing: the roman-rank
      // anchor is what makes a family match a RANK rather than a name. This is the ONLY family whose
      // versionless form prints - every older one measured 0 such lines - so the refusal is of a real shape now.
      ("Lay on Hands", SpellClass.Pal),
      // Necromancer - and this mask OVERRIDES the data file instead of reading it. `spells.txt` classifies the AA by
      // rank (`Life Burn I..V` mask 1024 = Nec already, `VI..X` mask 512 = Shaman), and the Shaman half is wrong data:
      // the operator states it as a necromancer ability outright, and every capture agrees - each caster of a ranked
      // form (Coas, Shennron, Atvar, Virul, Tyrtan, Akinaara - 149 lines) resolves to Necromancer on their OTHER casts,
      // with these very lines as the only Shaman/Shd evidence in the files against them. Declaring the family single-bit
      // makes seeding write "Necromancer" over the per-rank label for all ten ranks, so the class column cannot flip
      // depending on which rank was cast. The rank still has to exist in the file to claim anything, as everywhere else.
      ("Life Burn", SpellClass.Nec),
      // Three more AA families (user-added 2026-11), each one single-bit in the data exactly as the user named it:
      // Area Taunt 9 ranks all War(1) / 40 cast lines (Fllint, Foob, Rune, Virul); Cannibalization 27 ranks all
      // Shm(512) / 1,641 lines (Jondolar 421, Jazrakhan 219, Carblis 212) - the heaviest new family in the corpus;
      // Leech Touch 2 ranks all Shd(16) / 222 lines (Reisil, Thulor, Ketruh). Every rank a client prints exists in
      // the data, so no family here runs into the silence gate on today's content, and none of the cast lines is
      // article- or possessive-shaped.
      ("Area Taunt", SpellClass.War),
      ("Cannibalization", SpellClass.Shm),
      ("Leech Touch", SpellClass.Shd)
    ];

    // Pet-cast spell families: this exact spell is an ability of a beastlord's pet and never of the
    // player wearing the spellbook. The corpus separates the two Hobbles cleanly (12 files):
    // `Beorun begins casting Hobble of Spirits VI.` - 10 lines, casters are the very beastlords who
    // cast Paragon; `Stormclaw begins casting Hobble of Spirits Snare VI.` - ~24k lines, and Stormclaw's
    // own pet line says "My leader is Beorun". Caster claims Pet (R20-petspell), never an owner.
    internal static readonly (string Family, SpellClass Class)[] PetCastSpellFamilies =
    [
      ("Hobble of Spirits Snare", SpellClass.Bst)
    ];

    // singleton with set for unit test
    internal static EQDataStore Instance { get; set; } = new();

    private static readonly SpellAbbrvComparer AbbrvComparer = new();
    private readonly HashSet<SpellData> _allSpellData = [];
    private readonly Dictionary<string, bool> _oldSpellNamesDb = [];
    private readonly HashSet<string> _charmSpells = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, Dictionary<string, bool>> _charmCastMessages =
      new(StringComparer.OrdinalIgnoreCase);
    private readonly FrozenDictionary<string, string[]> _charmSuffixBuckets;
    private readonly int _charmSuffixWidth;
    private readonly SpellTreeNode _landsOnOtherTree = new();
    private readonly SpellTreeNode _landsOnYouTree = new();
    private readonly SpellTreeNode _wearOffTree = new();

    // definitely used in single thread
    private readonly Dictionary<string, string> _titleToClass = [];
    private readonly ConcurrentDictionary<string, byte> _allNpcs = new(StringComparer.OrdinalIgnoreCase);

    /*
     * The names that fight FOR the player (a bot, a hired soother, a clockwork). Same shape as _allNpcs and the same
     * case-insensitive key, because both files hold strings the client prints verbatim. What differs is what a hit means:
     * npcs.txt lists every creature the game can spawn, including these, so a row in it says "a thing exists with this
     * name" and nothing about whose side it stands on this night.
     */
    private readonly ConcurrentDictionary<string, byte> _allMercs = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, SpellData> _spellsAbbrvDb = new();
    private readonly ConcurrentDictionary<string, string> _spellsToClass = new();

    // Versioned-family ranks whose family carries a multi-bit class mask (`Battle Leap Warcry II`):
    // the data knows the rank, so R4's gate opens and the caster is claimed Player - but no class
    // label exists (Warrior OR Berserker), so GetSpellClass stays null and nothing writes one.
    private readonly ConcurrentDictionary<string, byte> _classAmbiguousFamilyRanks = new();

    private readonly ConcurrentDictionary<string, string> _spellAbbrvCache = new();
    private readonly ConcurrentDictionary<string, List<SpellData>> _spellsNameDb = new();
    private readonly ConcurrentDictionary<string, SpellData> _unknownSpellDb = new();
    // Per-spell effect slot data from data/spell-effects.json, keyed by SpellData.Id
    // (string). Populated at startup; consumed by ComputeHotTickInfo. See
    // memory project_dot_hot_validation Phase 2 + tools/spells/convert_spells.py.
    private readonly Dictionary<string, SpellEffects> _spellEffects = [];
    // Spell lookup by numeric ID string — populated alongside _spellsNameDb.
    // Consumed by SpellDetailsPopup to resolve [Spell N] references in effect text.
    private readonly Dictionary<string, SpellData> _spellsById = [];
    // Human-readable spell descriptions from data/spell-descriptions.json (keyed by
    // spell id string), emitted by convert_spells.py --dbstr. Populated at startup
    // and stamped onto SpellData.Description during spell loading.
    private readonly Dictionary<string, string> _spellDescriptions = [];
    private readonly ConcurrentDictionary<string, string> _classColors = new();
    private readonly ConcurrentDictionary<SpellClass, string> _classNames = new();
    private readonly ConcurrentDictionary<string, SpellClass> _classesByName = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<string> _sortedClassList = [];
    private readonly int _classListCount;

    // rank abbreviation
    private readonly HashSet<string> RankWords;
    // Roman rank suffix ("Rk. IV") -> source generated so the pattern is not JIT compiled on first use
    [GeneratedRegex(@"^M{0,3}(CM|CD|D?C{0,3})(XC|XL|L?X{0,3})(IX|IV|V?I{0,3})$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex RomanRegex();

    internal EQDataStore()
    {
      var spellList = new List<SpellData>();
      var charmMessages = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
      LifecycleManager.Register(this);

      RankWords = new(StringComparer.OrdinalIgnoreCase)
      {
        "Azia", "Beza", "Caza", "Third", "Fifth", "Octave"
      };

      // populate ClassNames from SpellClass enum and resource table
      foreach (var item in Enum.GetValues<SpellClass>())
      {
        if (Enum.GetName(item)?.ToUpperInvariant() is string { } resourceName)
        {
          var name = CombatRecordLookup.ClassLabelByEnumName(resourceName);
          if (!string.IsNullOrEmpty(name))
          {
            _classNames[item] = string.Intern(name);
            _classesByName[name] = item;
          }

          var color = CombatRecordLookup.ClassLabelByEnumName($"{resourceName}_COLOR");
          if (!string.IsNullOrEmpty(color))
          {
            _classColors[name] = color;
          }
        }
      }

      _sortedClassList.AddRange(_classNames.Values);
      _sortedClassList.Sort(StringComparer.OrdinalIgnoreCase);
      _classListCount = _sortedClassList.Count;

      // Player title mapping for /who queries
      ConfigUtil.ReadList(@"data\titles.txt").ForEach(line =>
      {
        var split = line.Split('=');
        if (split.Length == 2)
        {
          _titleToClass[split[0]] = split[0];
          foreach (var title in split[1].Split(','))
          {
            _titleToClass[title + " (" + split[0] + ")"] = split[0];
          }
        }
      });

      // Old Spell cache (EQEMU)
      ConfigUtil.ReadList(@"data\oldspells.txt").ForEach(line => _oldSpellNamesDb[line] = true);

      var procCache = new Dictionary<string, bool>();
      foreach (var line in ConfigUtil.ReadList(@"data\procs.txt").Where(line => line.Length > 0 && line[0] != '#'))
      {
        procCache[line] = true;
        procCache[$"New {line}"] = true;
      }

      LoadSpellEffects();
      LoadSpellDescriptions();

      foreach (ref var line in CollectionsMarshal.AsSpan(ConfigUtil.ReadList(@"data\spells.txt")))
      {
        try
        {
          var spellData = ParseCustomSpellData(line);
          if (spellData != null)
          {
            spellData.Proc = procCache.ContainsKey(spellData.Name) ? (byte)1 : (byte)0;
            spellList.Add(spellData);

            if (spellData.Charm)
            {
              _charmSpells.Add(spellData.Name);
              if (!string.IsNullOrWhiteSpace(spellData.LandsOnOther)) charmMessages.Add(spellData.LandsOnOther.Trim());
            }

            if (_spellsNameDb.TryGetValue(spellData.Name, out var spellDataList))
            {
              spellDataList.Add(spellData);
            }
            else
            {
              _spellsNameDb[spellData.Name] = [spellData];
            }

            if (!string.IsNullOrEmpty(spellData.Id))
            {
              _spellsById.TryAdd(spellData.Id, spellData);
            }

            if (_spellsAbbrvDb.TryAdd(spellData.NameAbbrv, spellData))
            {
            }
            else if (string.Compare(_spellsAbbrvDb[spellData.NameAbbrv].Name, spellData.Name, StringComparison.OrdinalIgnoreCase) < 0)
            {
              // try to keep the newest version
              _spellsAbbrvDb[spellData.NameAbbrv] = spellData;
            }

            // restricted received spells to only ADPS related
            if (!string.IsNullOrEmpty(spellData.LandsOnOther) && (spellData.Adps > 0 || spellData.IsBeneficial))
            {
              BuildSpellPath([.. spellData.LandsOnOther.Trim().Split(' ')], _landsOnOtherTree, spellData);
            }

            if (!string.IsNullOrEmpty(spellData.LandsOnYou) && (spellData.Adps > 0 || spellData.IsBeneficial))
            {
              BuildSpellPath([.. spellData.LandsOnYou.Trim().Split(' ')], _landsOnYouTree, spellData);
            }

            if (!string.IsNullOrEmpty(spellData.WearOff) && (spellData.Adps > 0 || spellData.IsBeneficial))
            {
              BuildSpellPath([.. spellData.WearOff.Trim().Split(' ')], _wearOffTree, spellData);
            }
          }
        }
        catch (OverflowException ex)
        {
          Log.Error("Error reading spell data", ex);
        }
      }

      // The word trees are written only while this data file is read; freeze them at the end of it. Freezing is what
      // swaps in the compact read form that SearchSpellPath probes by span, and it releases the builder dictionaries.
      _landsOnOtherTree.Freeze();
      _landsOnYouTree.Freeze();
      _wearOffTree.Freeze();

      // Include non-charm variants sharing these messages: the newest matching cast can veto a charm interpretation.
      foreach (var spell in spellList)
      {
        var message = spell.LandsOnOther?.Trim();
        if (string.IsNullOrEmpty(message) || !charmMessages.Contains(message)) continue;
        if (!_charmCastMessages.TryGetValue(spell.Name, out var messages))
          _charmCastMessages[spell.Name] = messages = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
        messages[message] = spell.Charm && (!messages.TryGetValue(message, out var prior) || prior);
      }
      var charmSuffixes = spellList.Where(spell => spell.Charm && !string.IsNullOrWhiteSpace(spell.LandsOnOther))
        .Select(spell => spell.LandsOnOther.TrimEnd()).Distinct(StringComparer.OrdinalIgnoreCase)
        .OrderByDescending(suffix => suffix.Length).ToArray();
      // Short tail keys reject misses cheaply; each bucket still validates full suffixes longest first.
      _charmSuffixWidth = charmSuffixes.Length == 0 ? 1 : Math.Min(4, charmSuffixes.Min(suffix => suffix.Length));
      _charmSuffixBuckets = charmSuffixes
        .GroupBy(suffix => CharmSuffixKey(suffix).ToString(), StringComparer.OrdinalIgnoreCase)
        .ToFrozenDictionary(group => group.Key, group => group.ToArray(), StringComparer.OrdinalIgnoreCase);

      var keepOut = new Dictionary<string, byte>();

      var itemSpellsCache = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
      foreach (var line in ConfigUtil.ReadList(@"data\itemspells.txt").Where(line => line.Length > 0 && line[0] != '#'))
      {
        itemSpellsCache[StringCache.GetOrAddExact(line)] = true;
      }

      foreach (ref var spell in CollectionsMarshal.AsSpan(spellList))
      {
        _allSpellData.Add(spell);

        // ignore spells tied to items for building spell class cache
        if (itemSpellsCache.ContainsKey(spell.Name)) continue;

        // exact class match
        if (spell.Level < 255 && _classNames.TryGetValue((SpellClass)spell.ClassMask, out var theClassName))
        {
          // Obviously illusions are bad to look for
          // Call of Fire is Ranger only and self target but VT clickie lets warriors use it
          if (!spell.NameAbbrv.Contains("Illusion", StringComparison.OrdinalIgnoreCase) &&
            !spell.NameAbbrv.Contains("Mount", StringComparison.OrdinalIgnoreCase) &&
            !spell.NameAbbrv.EndsWith(" gate", StringComparison.OrdinalIgnoreCase) &&
            !spell.NameAbbrv.Contains(" Synergy", StringComparison.OrdinalIgnoreCase) &&
            !spell.NameAbbrv.Contains("Call of Fire", StringComparison.OrdinalIgnoreCase) &&
            !spell.NameAbbrv.Contains("Pet Heal", StringComparison.OrdinalIgnoreCase) &&
            !(spell.ClassMask == (int)SpellClass.Clr && spell.NameAbbrv.Contains("Effect")) &&
            !(spell.ClassMask == (int)SpellClass.Brd && spell.Level >= 250))
          {
            // these need to be unique and keep track if a conflict is found
            if (_spellsToClass.ContainsKey(spell.Name))
            {
              _spellsToClass.TryRemove(spell.Name, out _);
              keepOut[spell.Name] = 1;
            }
            else if (!keepOut.ContainsKey(spell.Name))
            {
              _spellsToClass[spell.Name] = theClassName;
            }
          }
        }
        else
        {
          // these need to be unique and keep track if a conflict is found
          if (_spellsToClass.ContainsKey(spell.Name))
          {
            _spellsToClass.TryRemove(spell.Name, out _);
            keepOut[spell.Name] = 1;
          }
        }
      }

      // Spires of the <class> (10 families x 9-15 ranks, each family single-class): every rank
      // carries the shared all-classes mask, so the loop above skips them - and that mask is also
      // shared with off-class procs, which is why the name pattern is mandatory. Single-bit rows
      // only: a rank bound to multiple classes is not identity evidence for any one of them.
      foreach (var spell in _allSpellData)
      {
        if (spell.Name.StartsWith("Spire of the", StringComparison.OrdinalIgnoreCase)
          && spell.ClassMask is var mask && mask != 0 && (mask & (mask - 1)) == 0
          && _classNames.TryGetValue((SpellClass)mask, out var spireClass))
        {
          _spellsToClass[spell.Name] = spireClass;
        }
      }

      foreach (var (seedName, seedClass) in CuratedClassSpells)
      {
        if (_classNames.TryGetValue(seedClass, out var seedClassName))
        {
          _spellsToClass[seedName] = seedClassName;
        }
      }

      // Versioned families: seed every rank the data knows (all log-printed versions are present in
      // spells.txt - verified per version) so GetSpellClass answers for them. That is the second gate
      // on both cast rules: a future rank absent from the data files fails the gate and claims
      // NOTHING, so new content degrades to silence rather than to a guess. Pet families seed too -
      // the class label describes the spellbook owner and also feeds the registry's active-class map.
      foreach (var spell in _allSpellData)
      {
        if (TryGetVersionedFamily(spell.Name, ClassSafeSpellFamilies, out var familyClass)
          || TryGetVersionedFamily(spell.Name, PetCastSpellFamilies, out familyClass))
        {
          if (_classNames.TryGetValue(familyClass, out var familyClassName))
          {
            _spellsToClass[spell.Name] = familyClassName;
          }
          else if ((familyClass & (familyClass - 1)) != 0)
          {
            /*
             * Multi-bit family: rank known for the identity gate, deliberately no class label - and a label the loop
             * above already wrote gets REMOVED, because declaring a name ambiguous is this application saying it will
             * not derive a class from it. `Life Burn` is what forced the removal rather than leaving it implicit:
             * spells.txt masks ranks I-V Nec(1024) and VI-X Shaman(512) - one name, two class lines, split by rank -
              * while every
             * caster of a ranked form in eleven captures (Coas, Shennron, Atvar, Virul) is a NECROMANCER by the ten
             * thousand other spells he casts, and the only Shaman sightings those files hold against them are these
             * very lines. Silence beats a coin flip, and it beats a flip the data itself dealt.
             */
            _classAmbiguousFamilyRanks[spell.Name] = 1;
            _spellsToClass.TryRemove(spell.Name, out _);
          }
        }
      }

      // load NPCs
      foreach (ref var line in CollectionsMarshal.AsSpan(ConfigUtil.ReadList(@"data\npcs.txt")))
      {
        if (line?.Trim() is string trimmed && trimmed.Length > 0)
        {
          _allNpcs[string.Intern(trimmed)] = 1;
        }
      }

      // The merc table. Optional by the same rule as every other data file: ReadList hands back an empty list when the
      // file is absent, so a build without mercs.txt classifies exactly as it did before this table existed.
      foreach (ref var line in CollectionsMarshal.AsSpan(ConfigUtil.ReadList(@"data\mercs.txt")))
      {
        if (line?.Trim() is string trimmed && trimmed.Length > 0)
        {
          _allMercs[StringCache.GetOrAdd(trimmed)] = 1;
        }
      }

      return;
    }

    public bool IsOldSpell(string name) => !string.IsNullOrEmpty(name) && _oldSpellNamesDb.ContainsKey(name);
    internal bool IsKnownNpc(string npc) => !string.IsNullOrEmpty(npc) && _allNpcs.ContainsKey(StringCache.GetOrAdd(npc));
    internal bool IsKnownMerc(string merc) => !string.IsNullOrEmpty(merc) && _allMercs.ContainsKey(StringCache.GetOrAdd(merc));
    internal bool IsPlayerSpell(string name) => GetSpellByName(name)?.ClassMask > 0;
    internal bool IsCharmSpell(string name) => !string.IsNullOrEmpty(name) && _charmSpells.Contains(name);
    internal bool HasCharmCandidateMessage(string name) => _charmCastMessages.ContainsKey(name);

    internal bool TryMatchCharmCast(string name, string message, out bool charm)
    {
      charm = false;
      return _charmCastMessages.TryGetValue(name, out var messages) && messages.TryGetValue(message, out charm);
    }

    internal bool TryGetCharmLanding(string action, out string target, out string message)
    {
      target = message = null;
      if (string.IsNullOrEmpty(action) || action.Length <= _charmSuffixWidth) return false;
      if (!_charmSuffixBuckets.GetAlternateLookup<ReadOnlySpan<char>>()
        .TryGetValue(CharmSuffixKey(action), out var suffixes)) return false;
      foreach (var suffix in suffixes)
      {
        if (action.Length <= suffix.Length || !action.EndsWith(suffix, StringComparison.OrdinalIgnoreCase)) continue;
        target = action[..^suffix.Length].Trim();
        if (target.Length == 0) return false;
        message = suffix.Trim();
        return true;
      }
      return false;
    }

    internal string GetClassFromTitle(string title) => _titleToClass.GetValueOrDefault(title);
    internal List<string> GetClassList() => [.. _sortedClassList];
    internal int GetClassListCount() => _classListCount;
    internal bool IsValidClassName(string className) => !string.IsNullOrEmpty(className) && _classesByName.ContainsKey(className);

    // Player-castable spells for the trigger SpellPickerDialog. One entry per
    // spell abbreviation (mirrors GetAllCategories' use of _spellsAbbrvDb so
    // ranks collapse to a single row). Phase-agnostic — the SpellPickerFilter
    // applies search/class/category narrowing. See memory project-trigger-spell-picker.
    internal IEnumerable<SpellData> GetSpellsForPicker() => _spellsAbbrvDb.Values.Where(s => s.ClassMask > 0);

    // Spells no class can cast: item clicks and procs, NPC spells, abilities. spells.txt
    // carries nothing that tells item spells from NPC ones, so the picker offers them as
    // a single opt-in group rather than mixing them into the class spells.
    internal IEnumerable<SpellData> GetNoClassSpellsForPicker() => GetSpellsForBrowser().Where(s => s.ClassMask == 0);

    // All spells, deduped by abbreviation (one row per unique name), sorted by name.
    // Unlike GetSpellsForPicker(), includes NPC/ability entries (no ClassMask filter).
    internal IEnumerable<SpellData> GetSpellsForBrowser() =>
      _spellsAbbrvDb.Values
        .Where(static s => !string.IsNullOrWhiteSpace(s.Name) &&
                           !(s.Name.Length >= 2 && char.IsLetter(s.Name[0]) && s.Name[1..].All(char.IsDigit)))
        .OrderBy(s => s.Name, StringComparer.OrdinalIgnoreCase);

    // Sorted distinct SPA numbers that appear in the loaded spell-effects data (SPA 254
    // excluded — it marks unused slots). Used to populate the Spell Browser "Has Effect"
    // filter dropdown so the list reflects only effects actually present in this patch.
    internal IEnumerable<int> GetUsedSpas() =>
      _spellEffects.Values
        .Where(e => e.Slots != null)
        .SelectMany(e => e.Slots)
        .Select(s => s.Spa)
        .Where(spa => spa != 254)
        .Distinct()
        .OrderBy(spa => spa);

    // Map a class display name (as returned by GetClassList /
    // PlayerRegistry.GetDefaultPlayerClass) to its SpellClass flag, for the
    // spell picker's class filter. Null when the name isn't a known class.
    internal SpellClass? GetSpellClassByName(string className) =>
      !string.IsNullOrEmpty(className) && _classesByName.TryGetValue(className, out var cls) ? cls : null;

    public string AbbreviateSpellName(string spell)
    {
      if (_spellAbbrvCache.TryGetValue(spell, out var cached))
        return cached;

      // Split once into tokens
      var parts = spell.Split(' ', StringSplitOptions.RemoveEmptyEntries);
      var count = parts.Length;

      // --- Handle "<name> Rk. I|II|III|..."
      if (count >= 3 &&
          parts[count - 2].Equals("Rk.", StringComparison.OrdinalIgnoreCase) &&
          IsRoman(parts[count - 1]))
      {
        count -= 2;
      }

      // --- Strip other trailing rank indicators
      while (count > 0)
      {
        var last = parts[count - 1];

        if (RankWords.Contains(last))
        {
          count--;
          continue;
        }

        if (IsRoman(last))
        {
          count--;
          continue;
        }

        if (int.TryParse(last, out _))
        {
          count--;
          continue;
        }

        break; // reached base name
      }

      // If nothing removed → return original
      if (count == parts.Length)
      {
        var unchanged = StringCache.GetOrAddExact(spell);
        _spellAbbrvCache[spell] = unchanged;
        return unchanged;
      }

      // Rebuild abbreviated name
      var result = string.Join(" ", parts, 0, count);

      var abbreviated = StringCache.GetOrAddExact(result);
      _spellAbbrvCache[spell] = abbreviated;
      return abbreviated;

      bool IsRoman(string s) => RomanRegex().IsMatch(s);
    }


    /*
     * How many spell names this process has been told about but holds no data for — the size of R21's second feed (a cast
     * line resolves its token through AddUnknownSpell), and the reason the store is per-run state rather than read-only data:
     * parsing one capture changes which names the NEXT parse considers "a spell the game printed", which reaches identity and
     * therefore the fight rows. `Clear` empties it; tests that measure a capture reset it first (PipelineHarness).
     */
    internal int UnknownSpellCount => _unknownSpellDb.Count;

    internal SpellData AddUnknownSpell(string spellName)
    {
      if (!_unknownSpellDb.TryGetValue(spellName, out var result))
      {
        // unknown spell
        var spellData = new SpellData
        {
          Id = StringCache.GetOrAddExact(spellName),
          Name = StringCache.GetOrAddExact(spellName),
          NameAbbrv = StringCache.GetOrAddExact(AbbreviateSpellName(spellName)),
          IsUnknown = true
        };
        _unknownSpellDb[spellName] = spellData;
        result = spellData;
      }
      return result;
    }

    internal string GetClassColor(string className)
    {
      if (!string.IsNullOrEmpty(className) && _classColors.TryGetValue(className, out var color))
      {
        return color;
      }
      return null;
    }

    internal SpellClass? GetClassEnum(string className)
    {
      if (!string.IsNullOrEmpty(className) && _classesByName.TryGetValue(className, out var theClass))
      {
        return theClass;
      }
      return 0;
    }

    internal string GetSpellClass(string name)
    {
      if (!string.IsNullOrEmpty(name) && _spellsToClass.TryGetValue(name, out var result))
      {
        return result;
      }
      return null;
    }

    // SpellClass -> canonical class label ("Berserker"). Evidence that is not a spell name (the
    // frenzy verb in DamageLineParser) uses this to ride the same registry vocabulary as the
    // cast-based writes; an unset host label lookup answers empty, which PlayerRegistry refuses.
    internal string GetClassLabel(SpellClass spellClass) =>
      _classNames.TryGetValue(spellClass, out var name) ? name : string.Empty;

    // True for a versioned-family rank the data files know whose class cannot be narrowed below a
    // set (War|Ber). R4 accepts these through its "the data knows this rank" gate; the registry's
    // class map never sees them.
    internal bool IsClassAmbiguousFamilyRank(string name) =>
      !string.IsNullOrEmpty(name) && _classAmbiguousFamilyRanks.ContainsKey(name);

    // Catalog R4 tier 1: spell identity alone proves the caster is a player of one class, no
    // corroboration needed. The curated epics/Minstrels and every single-bit Spire row are seeded
    // into _spellsToClass at load precisely because their raw masks cannot express this.
    internal static bool IsClassSafeSpellName(string name)
      => !string.IsNullOrEmpty(name)
        && (name.StartsWith("Spire of", StringComparison.OrdinalIgnoreCase)
            || Array.Exists(CuratedClassSpells, s => string.Equals(s.Spell, name, StringComparison.OrdinalIgnoreCase))
            || MatchesVersionedFamily(name, ClassSafeSpellFamilies));

    // R20: exact pet-cast spell family with a roman rank (`Hobble of Spirits Snare VI`). The bare
    // family and any non-rank tail (`Snare VI` under the player prefix) match nothing.
    internal static bool IsPetCastSpellName(string name)
      => !string.IsNullOrEmpty(name) && MatchesVersionedFamily(name, PetCastSpellFamilies);

    // Family + " " + roman rank. The rank must be the whole tail: that anchor is load-bearing, it is
    // what keeps the player family `Hobble of Spirits` from matching the pet's `... Snare VI`, and
    // keeps `Boastful Bellow` (never printed versionless in any capture) from matching on its own.
    private static bool MatchesVersionedFamily(string name, (string Family, SpellClass Class)[] table)
      => TryGetVersionedFamily(name, table, out _);

    private static bool TryGetVersionedFamily(string name, (string Family, SpellClass Class)[] table, out SpellClass spellClass)
    {
      foreach (var (family, cls) in table)
      {
        if (name.Length > family.Length + 1
          && name[family.Length] == ' '
          && name.StartsWith(family, StringComparison.OrdinalIgnoreCase)
          && RomanRegex().IsMatch(name[(family.Length + 1)..]))
        {
          spellClass = cls;
          return true;
        }
      }

      spellClass = default;
      return false;
    }

    public SpellData GetSpellByAbbrv(string abbrv)
    {
      if (!string.IsNullOrEmpty(abbrv) && !Labels.IsUnassignedOwner(abbrv) && _spellsAbbrvDb.TryGetValue(abbrv, out var value))
      {
        return value;
      }

      return null;
    }

    internal SpellData GetSpellDataByName(string name)
    {
      if (_spellsAbbrvDb.TryGetValue(name, out var spellData))
        return spellData;
      if (_spellsNameDb.TryGetValue(name, out var list))
        return list.Find(item => item.Adps > 0);
      return null;
    }

    internal SpellData GetDetSpellByName(string name)
    {
      SpellData spellData = null;
      if (!string.IsNullOrEmpty(name) && name != Labels.UnkSpell && _spellsNameDb.TryGetValue(name, out var spellList))
      {
        spellData = spellList.Find(item => !item.IsBeneficial);
      }

      return spellData;
    }

    public SpellData GetDamagingSpellByName(string name)
    {
      SpellData spellData = null;
      if (!string.IsNullOrEmpty(name) && name != Labels.UnkSpell && _spellsNameDb.TryGetValue(name, out var spellList))
      {
        spellData = spellList.Find(item => item.Damaging > 0);
      }

      return spellData;
    }

    public bool SpellHasInstantDamage(SpellData spell)
    {
      if (spell == null) return false;
      if (spell.Duration == 0) return true;
      var effects = GetSpellEffects(spell.Id);
      return effects?.Slots?.Any(s => s.Spa == SpaInstantDamage && s.Base1 < 0) ?? false;
    }

    // Returns a beneficial spell entry under this name (used by HealingValidator
    // to look up Target type for the AoE-heal filter). The historical filter was
    // `Damaging < 0` (live-EQ convention where healing spells carry a negative
    // Damaging value) but `convert_spells.py:239` only ever emits `Damaging` as
    // `0` or `1` for Dalaya, so the old filter never matched -- HealingValidator
    // was a silent no-op on every Dalaya log. The new filter `IsBeneficial &&
    // Damaging > 0` finds any beneficial spell with observable log output, which
    // is enough for the AoE check (the caller cares about Target, not whether
    // the spell heals specifically).
    internal SpellData GetHealingSpellByName(string name)
    {
      SpellData spellData = null;
      if (!string.IsNullOrEmpty(name) && name != Labels.UnkSpell && _spellsNameDb.TryGetValue(name, out var spellList))
      {
        spellData = spellList.Find(item => item.IsBeneficial && item.Damaging > 0);
      }

      return spellData;
    }

    // HoT-specific lookup. Several Dalaya spells exist twice in spells.txt under the
    // same name: a player-cast entry (Level <= 250, Duration=0, just the cast frame)
    // and a server-side recourse/autocast entry (Level=255, Duration > 0, the HoT
    // tick effect). Example: "Relic: Sihala's Empathy" (id 1076 + id 7591), where
    // 1076 autocasts 7591 — the log line shows the spell name but the ticking
    // effect is the level-255 variant. GetSpellByName's level-prefer logic
    // returns the player-cast entry, hiding the HoT signal. This lookup walks
    // the full spell list and returns the first entry with both Duration > 0 and
    // IsBeneficial set, regardless of level.
    public SpellData GetHotSpellByName(string name)
    {
      if (string.IsNullOrEmpty(name) || name == Labels.UnkSpell)
      {
        return null;
      }

      if (!_spellsNameDb.TryGetValue(name, out var spellList))
      {
        return null;
      }

      return spellList.Find(item => item.Duration > 0 && item.IsBeneficial);
    }

    public IEnumerable<string> GetAllCategories() =>
      _spellsAbbrvDb.Values
        .Where(s => !string.IsNullOrEmpty(s.Category))
        .SelectMany(s => s.Category.Split(';'))
        .Distinct()
        .OrderBy(c => c);

    public SpellData GetSpellByName(string name)
    {
      SpellData spellData = null;

      if (!string.IsNullOrEmpty(name) && name != Labels.UnkSpell && _spellsNameDb.TryGetValue(name, out var spellList))
      {
        if (spellList.Count <= 10)
        {
          foreach (var spell in CollectionsMarshal.AsSpan(spellList))
          {
            if (spellData == null || (spellData.Level < spell.Level && spell.Level <= 250) || (spellData.Level > 250 && spell.Level <= 250))
            {
              spellData = spell;
            }
          }
        }
        else
        {
          spellData = spellList.LastOrDefault();
        }
      }

      return spellData;
    }

    internal bool TryGetLandsOnOther(LineWords split, int lastIndex, out SpellTreeResult found, out string player)
    {
      player = null;
      found = SearchSpellPath(_landsOnOtherTree, split, lastIndex);

      if (found.SpellData.Count > 0 && found.DataIndex > -1)
      {
        player = split.JoinRaw(0, found.DataIndex + 1);
        if (player.EndsWith("'s", StringComparison.OrdinalIgnoreCase))
        {
          // if string is only 2 then it must be invalid
          player = (player.Length > 2) ? player[..^2] : null;
        }

        found.SpellData = FindByLandsOn(player, found.SpellData);
        return true;
      }

      return false;
    }

    internal bool TryGetLandsOnYou(LineWords split, int lastIndex, out SpellTreeResult found)
    {
      found = SearchSpellPath(_landsOnYouTree, split, lastIndex);

      if (found.DataIndex == 0 && found.SpellData.Count > 0)
      {
        found.SpellData = FindByLandsOn(ConfigUtil.PlayerName, found.SpellData);

        // check Adps
        var spellDataSet = AdpsTracker.Instance.GetLandsOnSpells(found.SpellData[0].LandsOnYou);
        if (spellDataSet != null)
        {
          var spellData = spellDataSet.Count == 1 ? spellDataSet.First() : FindPreviousCast(ConfigUtil.PlayerName, [.. spellDataSet], true);

          // this only handles latest versions of spells so an older one may have given us the landsOn string and then it wasn't found
          // for some spells this makes sense because of the level requirements and it wouldn't do anything but thats not true for all of them
          // need to handle older spells and multiple rate values
          if (spellData != null)
          {
            AdpsTracker.Instance.UpdateAdps(spellData);
          }
        }

        return true;
      }

      return false;
    }

    internal bool TryGetWearOff(LineWords split, int lastIndex, out SpellTreeResult found)
    {
      found = SearchSpellPath(_wearOffTree, split, lastIndex);

      if (found.DataIndex == 0 && found.SpellData.Count > 0)
      {
        found.SpellData = FindByLandsOn(split.StringAt(0), found.SpellData);

        // check Adps
        var spellDataSet = AdpsTracker.Instance.GetWearOffSpells(found.SpellData[0].WearOff);
        if (spellDataSet != null)
        {
          var spellData = spellDataSet.First();
          AdpsTracker.Instance.RemoveWearOff(spellData);
        }

        return true;
      }

      return false;
    }

    // Loads data/spell-effects.json into _spellEffects. Called once from the
    // constructor before spells.txt is parsed. Errors are logged but non-fatal —
    // ComputeHotTickInfo will simply return null for spells with no effect data,
    // and existing ADPS/breakdown features continue to work from spells.txt alone.
    private void LoadSpellEffects()
    {
      const string path = @"data\spell-effects.json";
      try
      {
        if (!File.Exists(path))
        {
          Log.Warn($"spell-effects sidecar not found at {path}; ComputeHotTickInfo will return null for all spells");
          return;
        }

        var json = File.ReadAllText(path);
        var options = new JsonSerializerOptions { PropertyNameCaseInsensitive = true };
        var dict = JsonSerializer.Deserialize<Dictionary<string, SpellEffects>>(json, options);
        if (dict == null) return;

        foreach (var (id, effects) in dict)
        {
          _spellEffects[string.Intern(id)] = effects;
        }
      }
      catch (IOException ex)
      {
        Log.Error("Error reading spell-effects.json", ex);
      }
      catch (JsonException ex)
      {
        Log.Error("Error parsing spell-effects.json", ex);
      }
    }

    // Loads data/spell-descriptions.json into _spellDescriptions. Called once from
    // the constructor before spells.txt is parsed. Non-fatal — descriptions are
    // cosmetic; all other features continue to work if the file is absent.
    private void LoadSpellDescriptions()
    {
      const string path = @"data\spell-descriptions.json";
      try
      {
        if (!File.Exists(path))
        {
          Log.Warn($"spell-descriptions sidecar not found at {path}; spell descriptions will not be available");
          return;
        }

        var json = File.ReadAllText(path);
        var dict = JsonSerializer.Deserialize<Dictionary<string, string>>(json);
        if (dict == null) return;

        foreach (var (id, desc) in dict)
        {
          _spellDescriptions[string.Intern(id)] = desc;
        }
      }
      catch (IOException ex)
      {
        Log.Error("Error reading spell-descriptions.json", ex);
      }
      catch (JsonException ex)
      {
        Log.Error("Error parsing spell-descriptions.json", ex);
      }
    }

    // Returns the SpellData for a numeric spell ID, or null when not found.
    // Used by SpellDetailsPopup to resolve [Spell N] references in effect text.
    internal SpellData GetSpellById(int id) =>
      _spellsById.TryGetValue(id.ToString(CultureInfo.InvariantCulture), out var s) ? s : null;

    // Returns the effect-slot data for a spell, or null when the spell isn't in
    // the sidecar (Healing Increment placeholders, etc.).
    internal SpellEffects GetSpellEffects(string spellId)
    {
      return !string.IsNullOrEmpty(spellId) && _spellEffects.TryGetValue(spellId, out var effects) ? effects : null;
    }

    // SPA effect id constants.
    private const int SpaCurrentHp = 0;           // periodic HP delta (DoT tick / HoT tick)
    private const int SpaCurrentHpRepeating = 100;
    private const int SpaInstantDamage = 79;       // one-shot HP loss on landing (initial DD hit)

    // Computes the expected per-tick healing for a HoT spell cast by a player of
    // the given level and class. Returns null when the spell has no HoT slot in
    // the sidecar (direct heals, non-periodic spells, items without effect data).
    //
    // Output components:
    //   PerTickAmount       — spell-data base value scaled by Calc formula at
    //                         tick=1 (gear/AA modifiers NOT applied; this is the
    //                         spell-data baseline only).
    //   TickIntervalSeconds — 2 for Druid casters (Dalaya-specific HoT cadence),
    //                         else 6 (standard EverQuest server tick).
    //   TickCount           — durationSeconds / tickIntervalSeconds.
    //   TotalExpected       — PerTickAmount * TickCount.
    //
    // See memory project_dot_hot_validation Phase 2. Note: the Druid 2s override
    // is keyed on the caster's class only — a non-Druid clicking a Druid-line HoT
    // item gets the 6s interval, which may be wrong if the server resolves tick
    // rate by spell line rather than caster class. Phase 3 verification will
    // surface that signal if it shows up.
    // Name-based overload. Resolves dual-entry autocast spells correctly by
    // routing through GetHotSpellByName (which prefers the Duration > 0 entry).
    // Example: log line for "Relic: Sihala's Empathy" — the player-cast entry
    // (id 1076) has no SPA 100, but the autocast'd HoT effect (id 7591) does.
    internal HotTickInfo? ComputeHotTickInfo(string spellName, byte casterLevel, SpellClass casterClass)
    {
      var spell = GetHotSpellByName(spellName);
      return spell == null ? null : ComputeHotTickInfo(spell, casterLevel, casterClass);
    }

    internal HotTickInfo? ComputeHotTickInfo(SpellData spell, byte casterLevel, SpellClass casterClass)
    {
      if (spell == null) return null;

      var effects = GetSpellEffects(spell.Id);
      if (effects == null || effects.Slots == null) return null;

      // Find the first SPA 100 (Current_HP_Repeating) slot with a positive base
      // value (positive = heal, negative = damage). DoT classification belongs to
      // a sibling method; this one is HoT-only by contract.
      SpellSlotEffect hotSlot = null;
      foreach (var slot in effects.Slots)
      {
        if (slot.Spa == SpaCurrentHpRepeating && slot.Base1 > 0)
        {
          hotSlot = slot;
          break;
        }
      }

      // SPA 100 not found — fall back to SPA 0. Classic Dalaya regen spells
      // (Regeneration, Chloroplast, Pack variants) store per-tick HP restore
      // in SPA 0 with calc=100 rather than SPA 100. Guard with duration > 0
      // so instant heals (which also use SPA 0 but have durationBase=0) are
      // not mistaken for HoTs.
      if (hotSlot == null && (effects.DurationBase > 0 || effects.DurationCalc > 0))
      {
        foreach (var slot in effects.Slots)
        {
          if (slot.Spa == SpaCurrentHp && slot.Base1 > 0)
          {
            hotSlot = slot;
            break;
          }
        }
      }

      if (hotSlot == null) return null;

      var perTickAmount = SpellFormula.CalcValue(hotSlot.Calc, hotSlot.Base1, hotSlot.Max, tick: 1, casterLevel);
      var durationGameTicks = SpellFormula.CalcDuration(effects.DurationCalc, effects.DurationBase, casterLevel);
      // CalcDuration returns 0 when DurationCalc == 0, but Dalaya carries a real
      // DurationBase on those spells (e.g. Racing Flames, Prayer). The converter
      // treats DurationBase as the authoritative duration (see tools/spells/
      // convert_spells.py), so fall back to it rather than computing a zero tick
      // count — otherwise the HoT Effectiveness view shows 0 expected healing.
      if (durationGameTicks == 0 && effects.DurationBase > 0)
      {
        durationGameTicks = effects.DurationBase;
      }
      var durationSeconds = durationGameTicks * 6;
      var tickIntervalSeconds = casterClass == SpellClass.Dru ? 2 : 6;
      var tickCount = tickIntervalSeconds > 0 ? durationSeconds / tickIntervalSeconds : 0;
      var totalExpected = perTickAmount * tickCount;

      return new HotTickInfo(perTickAmount, tickIntervalSeconds, tickCount, totalExpected);
    }

    internal SpellData ParseCustomSpellData(string line)
    {
      SpellData spellData = null;
      if (!string.IsNullOrEmpty(line))
      {
        var data = line.Split('^');
        if (data.Length >= 11)
        {
          var duration = int.Parse(data[3], CultureInfo.InvariantCulture) * 6; // as seconds
          var beneficial = int.Parse(data[4], CultureInfo.InvariantCulture);
          var target = byte.Parse(data[6], CultureInfo.InvariantCulture);
          var classMask = ushort.Parse(data[7], CultureInfo.InvariantCulture);

          // deal with too big or too small values
          // all adps we care about is in the range of a few minutes
          if (duration > ushort.MaxValue)
          {
            duration = ushort.MaxValue;
          }
          else if (duration < 0)
          {
            duration = 0;
          }

          var level = byte.Parse(data[2], CultureInfo.InvariantCulture);

          spellData = new SpellData
          {
            Id = StringCache.GetOrAddExact(data[0]),
            Name = StringCache.GetOrAddExact(data[1]),
            NameAbbrv = StringCache.GetOrAddExact(AbbreviateSpellName(data[1])),
            Level = level,
            Duration = (ushort)duration,
            IsBeneficial = beneficial != 0,
            Target = target,
            MaxHits = ushort.Parse(data[5], CultureInfo.InvariantCulture),
            ClassMask = classMask,
            Damaging = short.Parse(data[8], CultureInfo.InvariantCulture),
            //CombatSkill = uint.Parse(data[9], CultureInfo.InvariantCulture),
            Resist = (SpellResist)int.Parse(data[10], CultureInfo.InvariantCulture),
            SongWindow = data[11] == "1" || data[11] == "-1",
            Adps = byte.Parse(data[12], CultureInfo.InvariantCulture),
            Mgb = data[13] == "1",
            Rank = byte.Parse(data[14], CultureInfo.InvariantCulture),
            // Dalaya keeps its own spells.txt layout (no Charm column; upstream inserted one at col 15 for live EQ).
            // Charm is derived from the spell's effect slots instead: SPA 22 is Charm.
            Charm = IsCharmByEffects(data[0]),
            HasAmbiguity = data[15] == "1" || data[16] == "1",
            LandsOnYou = StringCache.GetOrAddExact(data[17]),
            LandsOnOther = StringCache.GetOrAddExact(data[18]),
            WearOff = StringCache.GetOrAddExact(data[19]),
            // Cols 20 and 21 were added to the parser format in 1.1.3. Older
            // spells.txt files without these fields fall back to 0 (instant-cast,
            // no recast lockout), matching pre-extension behavior.
            CastingTimeMs = data.Length > 20 ? uint.Parse(data[20], CultureInfo.InvariantCulture) : 0,
            RecastTimeMs = data.Length > 21 ? uint.Parse(data[21], CultureInfo.InvariantCulture) : 0,
            Category = data.Length > 22 ? string.Intern(data[22]) : string.Empty,
            // Cols 23-25 (Skill/RecourseID/TimerID) are a later parser-format
            // extension. Skill is signed (-1 = no skill), so parse as int. Older
            // spells.txt files without these fields fall back to 0.
            Skill = data.Length > 23 ? int.Parse(data[23], CultureInfo.InvariantCulture) : 0,
            RecourseID = data.Length > 24 ? int.Parse(data[24], CultureInfo.InvariantCulture) : 0,
            TimerID = data.Length > 25 ? int.Parse(data[25], CultureInfo.InvariantCulture) : 0,
            // Cols 26-28 (Mana/Range/ResistMod) added after v1.2.0. Default to 0
            // on older spells.txt files.
            Mana = data.Length > 26 ? int.Parse(data[26], CultureInfo.InvariantCulture) : 0,
            Range = data.Length > 27 ? int.Parse(data[27], CultureInfo.InvariantCulture) : 0,
            ResistMod = data.Length > 28 ? int.Parse(data[28], CultureInfo.InvariantCulture) : 0,
            // Col 29 (IconId) added alongside spell-descriptions.json sidecar. Defaults
            // to 0 (no icon) on older spells.txt files.
            IconId = data.Length > 29 ? int.Parse(data[29], CultureInfo.InvariantCulture) : 0,
            // Col 30 (ClassLevels) added to carry per-class level requirements (16 values,
            // pipe-separated, 255 = can't cast). Older spells.txt files fall back to null,
            // and callers fall back to the single Level field in that case.
            ClassLevels = data.Length > 30 ? ParseClassLevels(data[30]) : null,
            Description = _spellDescriptions.TryGetValue(string.Intern(data[0]), out var desc) ? desc : string.Empty
          };
        }
      }

      return spellData;
    }

    // SPA 22 is Charm. Spell effects load before spells.txt is parsed, so the answer is ready when each row is built.
    private bool IsCharmByEffects(string spellId) =>
      !string.IsNullOrEmpty(spellId) && _spellEffects.TryGetValue(spellId, out var effects)
      && effects.Slots?.Any(slot => slot.Spa == 22) == true;

    private static byte[] ParseClassLevels(string raw)
    {
      var parts = raw.Split('|');
      if (parts.Length != 16) return null;
      var levels = new byte[16];
      for (var i = 0; i < 16; i++)
      {
        levels[i] = byte.TryParse(parts[i], out var v) ? v : (byte)255;
      }
      return levels;
    }

    private static SpellData FindPreviousCast(string player, IEnumerable<SpellData> output, bool isAdps = false)
    {
      foreach (var value in output)
      {
        if (value.Name == null) continue;
        if (isAdps && value.Adps <= 0) continue;

        var casts = RecordsStore.Instance.GetCastsBySpellName(value.Name, 8);
        foreach (var cached in casts)
        {
          var cast = cached.Cast;
          if (cast.Interrupted) continue;
          if (value.Target != (int)SpellTarget.Self || cast.Caster == player)
          {
            return value;
          }
        }
      }
      return null;
    }

    private static List<SpellData> FindByLandsOn(string player, List<SpellData> output)
    {
      List<SpellData> result = null;
      if (output.Count == 1)
      {
        result = output;
      }
      else if (output.Count > 1)
      {
        var foundSpellData = FindPreviousCast(player, output);
        if (foundSpellData == null)
        {
          // one more thing, if all the abbreviations look the same then we know the spell
          // even if the version is wrong. grab the newest
          result = (output.Distinct(AbbrvComparer).Count() == 1) ? [output.First()] : output;
        }
        else
        {
          result = [foundSpellData];
        }
      }

      return result;
    }
    public void Clear(bool serverChanged = true)
    {
      foreach (var spellData in _allSpellData)
      {
        spellData.SeenRecently = false;
      }
      _unknownSpellDb.Clear();
    }

    public void Shutdown() => Clear();

    internal static bool ResolveSpellAmbiguity(ReceivedSpell spell, double currentTime, out SpellData replaced)
    {
      replaced = null;

      var className = PlayerRegistry.Instance.GetPlayerClass(spell.Receiver, currentTime);
      var spellClass = (int)Instance.GetClassEnum(className);
      var subset = spell.Ambiguity.FindAll(test => test.Target == (int)SpellTarget.Self && spellClass != 0 && (test.ClassMask & spellClass) == spellClass);
      var distinct = subset.Distinct(AbbrvComparer).ToList();
      if (distinct.Count == 1)
      {
        replaced = distinct.First();
      }
      else
      {
        var recent = spell.Ambiguity.FirstOrDefault(spellData => spellData.SeenRecently);
        replaced = recent ?? spell.Ambiguity.First();
      }

      return replaced != null;
    }

    /// <summary>
    /// Searches for a spell path in the provided spell tree, walking the word view from `lastIndex` toward the head.
    /// A probe is the WORD SLICE itself — nothing about this walk allocates per level any more, which replaces one small
    /// string per tree level (5.3 M of them on one capture) and the result object that used to carry the answer back.
    /// A miss at level one, the common case, is still exactly one probe.
    /// </summary>
    public static SpellTreeResult SearchSpellPath(SpellTreeNode node, LineWords split, int lastIndex = -1)
    {
      if (lastIndex == -1)
      {
        lastIndex = split.Length - 1;
      }

      if (node.TryWord(split[lastIndex].Span, out var child))
      {
        if (lastIndex > 0)
        {
          return SearchSpellPath(child, split, lastIndex - 1);
        }

        return new SpellTreeResult { SpellData = child.SpellData, DataIndex = lastIndex };
      }

      return new SpellTreeResult { SpellData = node.SpellData, DataIndex = lastIndex };
    }

    private ReadOnlySpan<char> CharmSuffixKey(string text)
    {
      var key = text.AsSpan(text.Length - _charmSuffixWidth);
      // A cut surrogate pair cannot case-fold like the full suffix. Omit its low half; EndsWith still verifies it.
      return char.IsLowSurrogate(key[0]) ? key[1..] : key;
    }

    private static void BuildSpellPath(IReadOnlyList<string> data, SpellTreeNode node, SpellData spellData, int lastIndex = -1)
    {
      if (lastIndex == -1)
      {
        lastIndex = data.Count - 1;
      }

      if (data[lastIndex] == "'s")
      {
        node.SpellData.Add(spellData);
        node.SpellData.Sort(EQDataUtil.SpellDurationCompare);
      }
      else
      {
        if (!node.TryBuildingWord(data[lastIndex], out var child))
        {
          child = new SpellTreeNode();
          node.AddWord(data[lastIndex], child);
        }

        if (lastIndex == 0)
        {
          child.SpellData.Add(spellData);
          child.SpellData.Sort(EQDataUtil.SpellDurationCompare);
        }
        else
        {
          BuildSpellPath(data, child, spellData, lastIndex - 1);
        }
      }
    }
  }
}

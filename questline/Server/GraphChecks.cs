using System;
using System.Collections.Generic;
using System.Linq;
using questline.Graph;
using questline.Model;
using Vintagestory.API.Common;
using Vintagestory.API.Util;

namespace questline.Server;

/// <summary>
/// Checks that need the recipe graph, run once the game's recipes are loaded (and by the pack
/// checker, from a saved graph):
/// <list type="bullet">
/// <item>a task asks for something nothing in the game makes, drops or places;</item>
/// <item>a craft, smith, knap, clay-form, cook or smelt task asks for something not made that way;</item>
/// <item>a quest asks for something that needs an item the questline only asks for later;</item>
/// <item>a default-questline quest names a story item without a "discovered" gate.</item>
/// </list>
/// All are warnings: the quests still load.
/// </summary>
public class GraphChecks
{
    /// <summary>Codes that give away the story. The default questline never names them unless the player has found them first.</summary>
    public static readonly string[] Spoilers =
    [
        "game:jonas*", "game:eidolongearbox*", "game:nightvisiondevice*", "game:mechhelper*", "game:rustypart*",
        "game:tobtlocatorpart*", "game:lore*", "game:schematic*", "game:resonancearchive*", "game:statictranslocator*",
        "game:devgrowth*", "game:devplate*", "game:dpanel*", "game:devastationgrowth*", "game:devastatedsoil*",
        "game:clutter-devastation*", "game:eidolon*", "game:erel*",
    ];

    // The graph edge kinds each task type is credited from.
    static readonly Dictionary<string, string[]> MethodKinds = new()
    {
        ["craft"] = ["grid"],
        ["trade"] = ["trade"],
        ["smith"] = ["smithing"],
        ["knap"] = ["knapping"],
        ["clayform"] = ["clayforming"],
        ["cook"] = ["heat-cook", "heat-bake", "heat-smelt", "heat-convert", "heat-fire", "cooking"],
        ["smelt"] = ["cast", "heat-smelt"],
        ["harvest"] = ["drop"],
    };

    /// <summary>
    /// The edges a task of this type can be credited from. A harvest is a crop's drop, and the graph
    /// keeps no block classes, so a crop is known by its code (game:crop-spelt-9, a mod's crop-*);
    /// without that, anything a block drops (flint, sticks) would pass for a harvest.
    /// </summary>
    static bool Credits(string type, GraphEdge edge) =>
        MethodKinds.TryGetValue(type, out var kinds) && kinds.Contains(edge.Kind)
        && (type != "harvest" || edge.Source?[(edge.Source.IndexOf(':') + 1)..].StartsWith("crop-") == true);
    static readonly HashSet<string> ItemTasks = ["obtain", "harvest", "craft", "smith", "knap", "clayform", "cook", "smelt", "trade"];

    readonly QuestRegistry registry;
    readonly RecipeGraph graph;
    readonly GraphIndex index;
    HashSet<string> obtainable => index.Obtainable;
    string[] Candidates(string pattern) => index.Candidates(pattern);

    public List<string> Problems { get; } = [];

    /// <param name="blocks">Every block code: anything placed in the world can be had.</param>
    /// <param name="items">Every item code.</param>
    /// <param name="entities">Every creature code: their drops can be had.</param>
    public GraphChecks(QuestRegistry registry, RecipeGraph graph, IEnumerable<string> blocks, IEnumerable<string> items, IEnumerable<string> entities)
        : this(registry, new GraphIndex(graph, blocks, items, entities)) { }

    /// <summary>With an index already built: it depends only on the game, so a reload reuses it.</summary>
    public GraphChecks(QuestRegistry registry, GraphIndex index)
    {
        this.registry = registry;
        this.index = index;
        graph = index.Graph;
    }

    public List<string> Run()
    {
        var later = LaterTargets();
        foreach (var quest in registry.Quests.Values)
        {
            foreach (var task in quest.Tasks.Where(t => ItemTasks.Contains(t.Type) && t.Target != null && !t.Unchecked))
            {
                var matches = Candidates(task.Target).ToList();
                if (matches.Count == 0) continue;   // the loader already said it matches nothing

                if (!matches.Any(obtainable.Contains))
                {
                    Problems.Add($"{quest.Id}: nothing in the game makes, drops or places {task.Target}");
                    continue;
                }
                if (MethodKinds.ContainsKey(task.Type) && !matches.Any(code => graph.MadeBy(code).Any(e => Credits(task.Type, e))))
                {
                    Problems.Add($"{quest.Id}: {task.Type} task for {task.Target}, which nothing makes that way");
                }
                if (TooEarly(quest, matches, later) is { } why) Problems.Add($"{quest.Id}: {why}");
            }
        }

        foreach (var quest in registry.Quests.Values.Where(q => registry.ChaptersById.TryGetValue(q.ChapterId, out var c) && c.Questline == QuestRegistry.DefaultQuestline))
        {
            foreach (var why in SpoilerProblems(quest)) Problems.Add($"{quest.Id}: {why}");
        }
        return Problems;
    }


    #region Order

    /// <summary>For each code a task asks for, the quests that ask for it.</summary>
    Dictionary<string, List<QuestDef>> LaterTargets()
    {
        var byCode = new Dictionary<string, List<QuestDef>>();
        foreach (var quest in registry.Quests.Values)
        {
            foreach (var task in quest.Tasks.Where(t => ItemTasks.Contains(t.Type) && t.Target != null && !TaskDef.IsPattern(t.Target)))
            {
                if (!byCode.TryGetValue(task.Target, out var list)) byCode[task.Target] = list = [];
                list.Add(quest);
            }
        }
        return byCode;
    }

    /// <summary>
    /// Why a quest's item can't be made yet, if it can't: every way of making every code it
    /// accepts needs an input that only quests after this one ask for. One level deep.
    /// </summary>
    string TooEarly(QuestDef quest, List<string> matches, Dictionary<string, List<QuestDef>> askedFor)
    {
        var after = Descendants(quest);
        string reason = null;
        foreach (string code in matches)
        {
            var ways = graph.MadeBy(code);
            if (ways.Count == 0) return null;
            foreach (var edge in ways)
            {
                var blocker = edge.Inputs.FirstOrDefault(input => input.Codes.All(c =>
                    askedFor.TryGetValue(c, out var quests) && quests.All(q => after.Contains(q.Id))));
                if (blocker == null) return null;
                string blockerCode = blocker.Codes[0];
                reason ??= $"{code} needs {blockerCode}, which the questline only asks for later, in {askedFor[blockerCode][0].Id}";
            }
        }
        return reason;
    }

    HashSet<string> Descendants(QuestDef quest)
    {
        var seen = new HashSet<string>();
        var stack = new Stack<string>([quest.Id]);
        while (stack.Count > 0)
        {
            foreach (var next in registry.Dependents.GetValueOrDefault(stack.Pop()) ?? [])
            {
                if (seen.Add(next.Id)) stack.Push(next.Id);
            }
        }
        return seen;
    }

    #endregion

    #region Spoilers

    IEnumerable<string> SpoilerProblems(QuestDef quest)
    {
        var gated = quest.Requires?.Walk().OfType<DiscoveredRequirement>().Select(d => d.Pattern).ToList() ?? [];
        var named = quest.Tasks.Select(t => t.Target)
            .Concat(quest.Rewards.SelectMany(r => r.Options.Select(o => o.Item).Append(r.Item)))
            .Concat(quest.Page.SelectMany(b => b.Items.Append(b.Output)))
            .Append(quest.Icon)
            .Where(c => c != null).Distinct();
        foreach (string code in named)
        {
            string spoiler = Spoilers.FirstOrDefault(s => Covers(s, code));
            if (spoiler == null) continue;
            if (gated.Any(g => Covers(g, code))) continue;
            yield return $"names {code}, a story item ({spoiler}), without a \"discovered\" gate on it";
        }
    }

    /// <summary>
    /// Whether everything <paramref name="code"/> names falls under <paramref name="pattern"/>: the
    /// pattern matches the code as written. "game:jonas*" covers "game:jonasparts-*"; it doesn't
    /// cover "game:*", which asks for anything at all rather than naming a story item.
    /// </summary>
    static bool Covers(string pattern, string code) => pattern == code || WildcardUtil.Match(new AssetLocation(pattern), new AssetLocation(code));

    #endregion
}

/// <summary>
/// What the checks need from the game alone, built once per recipe graph: every code, sorted for
/// prefix search, and what can be had. A reload changes the quests, never this, so the server
/// keeps it; on a large pack building it takes seconds.
/// </summary>
public class GraphIndex
{

    readonly Dictionary<string, string[]> matchCache = [];
    readonly string[] allCodes;   // sorted, for prefix search

    public RecipeGraph Graph { get; }
    /// <summary>Every code that can be had in the game.</summary>
    public HashSet<string> Obtainable { get; }

    public GraphIndex(RecipeGraph graph, IEnumerable<string> blocks, IEnumerable<string> items, IEnumerable<string> entities)
    {
        Graph = graph;
        var blockList = blocks.ToList();
        var entityList = entities.ToList();
        allCodes = blockList.Concat(items).Concat(entityList).Distinct().OrderBy(c => c, StringComparer.Ordinal).ToArray();
        Obtainable = FindObtainable(blockList.Concat(entityList));
    }

    /// <summary>
    /// Everything that can be had: the seeds, then whatever an edge makes once all its inputs can
    /// be had. A worklist: each code, once had, wakes only the edges waiting on it, and each
    /// wildcard is matched against the known codes once.
    /// </summary>
    HashSet<string> FindObtainable(IEnumerable<string> seeds)
    {
        var have = new HashSet<string>();
        var queue = new Queue<string>();
        var waiting = new Dictionary<string, List<(int Edge, int Input)>>();
        var unmet = new int[Graph.Edges.Count];
        var inputMet = new List<bool[]>(Graph.Edges.Count);

        void Gain(string code)
        {
            if (have.Add(code)) queue.Enqueue(code);
        }

        for (int e = 0; e < Graph.Edges.Count; e++)
        {
            var edge = Graph.Edges[e];
            var met = new bool[edge.Inputs.Count];
            inputMet.Add(met);
            for (int i = 0; i < edge.Inputs.Count; i++)
            {
                var candidates = edge.Inputs[i].Codes.SelectMany(Candidates).ToList();
                if (edge.Inputs[i].Codes.Contains("*:*") || candidates.Count == 0 && edge.Inputs[i].Codes.Any(c => c.Contains('*') && !c.Contains(':')))
                {
                    met[i] = true;
                    continue;
                }
                unmet[e]++;
                foreach (string code in candidates)
                {
                    if (!waiting.TryGetValue(code, out var list)) waiting[code] = list = [];
                    list.Add((e, i));
                }
            }
            if (unmet[e] == 0) foreach (var output in edge.Outputs) Gain(output.Code);
        }

        foreach (string seed in seeds) Gain(seed);
        while (queue.Count > 0)
        {
            if (!waiting.TryGetValue(queue.Dequeue(), out var list)) continue;
            foreach (var (e, i) in list)
            {
                if (inputMet[e][i]) continue;
                inputMet[e][i] = true;
                if (--unmet[e] == 0) foreach (var output in Graph.Edges[e].Outputs) Gain(output.Code);
            }
        }
        return have;
    }

    public string[] Candidates(string pattern)
    {
        if (!matchCache.TryGetValue(pattern, out var codes)) matchCache[pattern] = codes = TaskDef.IsPattern(pattern) ? Matching(pattern).ToArray() : [pattern.Contains(':') ? pattern : "game:" + pattern];
        return codes;
    }

    /// <summary>Whether anything matching this code can be had.</summary>
    public bool IsObtainable(string pattern) => Candidates(pattern).Any(Obtainable.Contains);

    /// <summary>The known codes a pattern matches, found by the part before its first wildcard.</summary>
    IEnumerable<string> Matching(string pattern)
    {
        if (!pattern.Contains(':')) pattern = "game:" + pattern;
        // A regular expression has no prefix to search by: try every code.
        if (pattern.Contains(":@"))
        {
            var regex = new AssetLocation(pattern);
            foreach (string code in allCodes.Where(c => WildcardUtil.Match(regex, new AssetLocation(c)))) yield return code;
            yield break;
        }
        int star = pattern.IndexOf('*');
        if (star < 0)
        {
            if (Array.BinarySearch(allCodes, pattern, StringComparer.Ordinal) >= 0) yield return pattern;
            yield break;
        }

        string prefix = pattern[..star];
        var loc = new AssetLocation(pattern);
        int i = Array.BinarySearch(allCodes, prefix, StringComparer.Ordinal);
        if (i < 0) i = ~i;
        // A star in the domain matches everywhere; otherwise only codes starting with the prefix can.
        int start = prefix.Contains(':') ? i : 0;
        for (int j = start; j < allCodes.Length; j++)
        {
            string code = allCodes[j];
            if (prefix.Contains(':') && !code.StartsWith(prefix, StringComparison.Ordinal)) break;
            if (WildcardUtil.Match(loc, new AssetLocation(code))) yield return code;
        }
    }

}

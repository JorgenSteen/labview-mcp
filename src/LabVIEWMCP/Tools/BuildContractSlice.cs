using System.Text.Json;
using System.Text.Json.Nodes;
using LabVIEWMcp.Infra;

namespace LabVIEWMcp.Tools;

/// <summary>
/// One builder's part of a build contract (lvai_check_build_contract `forBuilder`).
///
/// WHY: measured 2026-11-18 over 94 agent transcripts, the contract file was read 59 times at 25 k
/// characters on average - every builder read every other builder's VIs, and what it read stayed
/// in its context for the rest of its run. The slice is the builder's own entries as the contract
/// wrote them (purpose and terminal descriptions included), only the named types they use, a ready
/// Call for each callee, and the waves its VIs fall into.
/// </summary>
internal static class BuildContractSlice
{
    internal sealed record Result(JsonObject Json, HashSet<string> Names);

    internal static Result? For(BuildContract.Document doc, string contractText, string builder,
                                IReadOnlyList<IReadOnlyList<BuildContract.Vi>> waves)
    {
        var mine = doc.Vis.Where(v => string.Equals(v.Builder, builder, StringComparison.OrdinalIgnoreCase)).ToList();
        if (mine.Count == 0) return null;

        var top = JsonNode.Parse(contractText, documentOptions: new JsonDocumentOptions
        {
            CommentHandling = JsonCommentHandling.Skip,
            AllowTrailingCommas = true,
        }) as JsonObject;
        var rawVis = top?["vis"] as JsonArray;
        var rawTypes = top?["types"] as JsonObject;

        var entries = new JsonArray();
        var typeNames = new SortedSet<string>(StringComparer.Ordinal);
        // every named type a terminal uses, nested ones included (Collect, upstream F5 fix)
        void CollectTypes(JsonObject entry)
        {
            foreach (var side in new[] { "inputs", "outputs" })
                if (entry[side] is JsonArray terminals)
                    foreach (var terminal in terminals)
                        if (terminal?["type"] is JsonValue t && t.TryGetValue<string>(out var type))
                            Collect(type, rawTypes, typeNames, 0);
        }
        foreach (var vi in mine)
        {
            var entry = rawVis is not null && vi.Index < rawVis.Count && rawVis[vi.Index] is JsonObject raw
                ? (JsonObject)raw.DeepClone()
                : new JsonObject { ["path"] = vi.Path };
            entry["callAs"] = vi.QualifiedName;
            entry["fullPath"] = vi.FullPath;
            CollectTypes(entry);
            entries.Add(entry);
        }

        // A callee's PANE beside its Call: the skeleton names the terminals, but the caller also
        // needs their types (a constant to feed, an indicator or shift register to take the
        // output) and which inputs are required. Until 2026-11-26 the slice had names only, and in
        // a CLD bench build the state-machine builder grepped build-contract.json three times for
        // its callees' types - the very read the slice exists to replace. Named types the callees
        // use go into `types` too.
        var byQualified = doc.Vis.GroupBy(v => v.QualifiedName, StringComparer.OrdinalIgnoreCase)
                                 .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);
        var skeletons = new JsonObject();
        var calleePanes = new JsonObject();
        foreach (var call in mine.SelectMany(v => v.Calls).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            var hit = BuildContract.Resolve(doc, byQualified, call);
            skeletons[call] = hit is { Count: 1 }
                ? ViTerminals.CallSkeleton(BuildContractTools.ToResult(hit[0]))
                : hit is null ? "not a VI of this contract" : "ambiguous - name it by its qualified name";
            if (hit is { Count: 1 })
                calleePanes[call] = Pane(hit[0], rawVis is not null && hit[0].Index < rawVis.Count
                                                     ? rawVis[hit[0].Index] as JsonObject : null);
        }
        foreach (var pane in calleePanes)
            if (pane.Value is JsonObject o) CollectTypes(o);

        var types = new JsonObject();
        foreach (var name in typeNames)
            if (rawTypes?[name] is { } literal) types[name] = literal.DeepClone();

        var myWaves = new JsonArray();
        for (var i = 0; i < waves.Count; i++)
        {
            var inWave = waves[i].Where(v => mine.Any(m => m.Index == v.Index)).Select(v => v.Path).ToList();
            if (inWave.Count > 0)
                myWaves.Add(new JsonObject
                {
                    ["wave"] = i,
                    ["vis"] = new JsonArray([.. inWave.Select(pathOf => (JsonNode)JsonValue.Create(pathOf)!)]),
                });
        }

        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var vi in mine) { names.Add(vi.Path); names.Add(vi.QualifiedName); names.Add(vi.FileName); }

        return new Result(new JsonObject
        {
            ["builder"] = builder,
            ["project"] = doc.Project,
            ["panePattern"] = doc.PanePattern,
            ["vis"] = entries,
            ["types"] = types,
            ["callSkeletons"] = skeletons,
            ["calleePanes"] = calleePanes,
            ["waves"] = myWaves,
        }, names);
    }

    /// <summary>
    /// Every named type a type literal uses - anywhere in it (`array{@Job}`), and the types THOSE
    /// use, as BuildContract.ExpandNamed reads them: the longest defined name wins. Only a type
    /// that WAS the whole terminal type was collected until 2026-11-30, so a slice held
    /// `Job Batch` = `cluster{...,array{@Job}.Jobs}` without `Job` and its builder could not
    /// resolve it (integration test, F5).
    /// </summary>
    private static void Collect(string type, JsonObject? rawTypes, SortedSet<string> into, int depth)
    {
        if (rawTypes is null || depth > 16 || !type.Contains('@')) return;
        for (var i = type.IndexOf('@'); i >= 0; i = type.IndexOf('@', i + 1))
        {
            var rest = type.AsSpan(i + 1);
            string? hit = null;
            foreach (var (key, _) in rawTypes)
                if (rest.StartsWith(key, StringComparison.Ordinal) && (hit is null || key.Length > hit.Length))
                    hit = key;
            if (hit is null || !into.Add(hit)) continue;
            if (rawTypes[hit] is JsonValue v && v.TryGetValue<string>(out var literal))
                Collect(literal, rawTypes, into, depth + 1);
        }
    }

    /// <summary>
    /// A callee's pane terminals - name, type, conIdx, connection - without the descriptions and
    /// purpose, which are the callee builder's business. Taken from the RAW entry when there is one,
    /// so a named type stays `@Name` and resolves through the slice's `types` as the builder's own
    /// entries do; the parsed terminals (types expanded) only stand in when the raw one is missing.
    /// </summary>
    private static JsonObject Pane(BuildContract.Vi vi, JsonObject? raw)
    {
        static JsonObject Keep(string name, string type, int? conIdx, string? connection)
        {
            var o = new JsonObject { ["name"] = name, ["type"] = type };
            if (conIdx is { } idx) o["conIdx"] = idx;
            if (connection is { } c) o["connection"] = c;
            return o;
        }
        JsonArray Side(string side, IEnumerable<BuildContract.Terminal> parsed)
        {
            if (raw?[side] is JsonArray terminals)
                return new([.. terminals.Select(t => (JsonNode)Keep(
                    (string?)t?["name"] ?? "",
                    (string?)t?["type"] ?? "",
                    t?["conIdx"] is JsonValue i && i.TryGetValue<int>(out var n) ? n : null,
                    (string?)t?["connection"]))]);
            return new([.. parsed.Select(t => (JsonNode)Keep(t.Name, t.Type, t.ConIdx, t.Connection))]);
        }
        return new JsonObject { ["inputs"] = Side("inputs", vi.Inputs), ["outputs"] = Side("outputs", vi.Outputs) };
    }
}

using CouchCoop.Mod.Server;

// SceneOrderDiff computes a compact order patch (dirty parents + roots) that
// reconstructs the exact new draw order from the last-sent structure, and falls back to the full array when the
// patch fails replay self-check or is not strictly smaller than the full array. Goldens for insert / remove /
// reorder / reparent / root changes, plus self-check + size/CPU-cap fallback. Pure; assert-or-throw.
internal static class SceneOrderDiffTests
{
    public static void Run()
    {
        ReorderSiblings();
        InsertChild();
        RemoveChild();
        Reparent();
        RootsReordered();
        FirstChildAndLostAllChildren();
        FallbackWhenTooManyDirtyParents();
        FallbackWhenPatchNotSmallerOrSelfCheckFails();
        NoChangeYieldsEmptyPatch();
    }

    private static SceneStructureIndex Index(string[] roots, params (string p, string[] c)[] children)
    {
        var map = new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal);
        foreach (var (p, c) in children)
        {
            map[p] = c;
        }

        return new SceneStructureIndex { RootIds = roots, ChildIdsByParent = map };
    }

    // Pre-order flatten of an index — the reference "what order does this structure represent" used by the tests.
    private static List<string> Flatten(SceneStructureIndex index)
    {
        var order = new List<string>();
        var stack = new Stack<string>();
        for (var i = index.RootIds.Count - 1; i >= 0; i--)
        {
            stack.Push(index.RootIds[i]);
        }

        while (stack.Count > 0)
        {
            var id = stack.Pop();
            order.Add(id);
            if (index.ChildIdsByParent.TryGetValue(id, out var kids))
            {
                for (var i = kids.Count - 1; i >= 0; i--)
                {
                    stack.Push(kids[i]);
                }
            }
        }

        return order;
    }

    // Apply a patch to an old index and flatten — mirrors the client, used to assert the emitted patch is correct.
    private static List<string> ApplyPatch(SceneStructureIndex oldIndex, SceneOrderPatch patch)
    {
        var children = new Dictionary<string, IReadOnlyList<string>>(oldIndex.ChildIdsByParent, StringComparer.Ordinal);
        foreach (var p in patch.Parents)
        {
            children[p.ParentId] = p.ChildIds;
        }

        var roots = patch.Roots ?? oldIndex.RootIds;
        var order = new List<string>();
        var stack = new Stack<string>();
        for (var i = roots.Count - 1; i >= 0; i--)
        {
            stack.Push(roots[i]);
        }

        while (stack.Count > 0)
        {
            var id = stack.Pop();
            order.Add(id);
            if (children.TryGetValue(id, out var kids))
            {
                for (var i = kids.Count - 1; i >= 0; i--)
                {
                    stack.Push(kids[i]);
                }
            }
        }

        return order;
    }

    // Build the pure diff patch (no size fallback) and assert it reconstructs the new order — the algorithm goldens
    // assert diff semantics directly, independent of the wire-size choice in TryComputePatch.
    private static SceneOrderPatch PatchOrThrow(SceneStructureIndex oldIndex, SceneStructureIndex newIndex, string label)
    {
        var (patch, _) = SceneOrderDiff.BuildPatch(oldIndex, newIndex);
        Assert(ApplyPatch(oldIndex, patch).SequenceEqual(Flatten(newIndex)), $"{label}: patch reconstructs the new order");
        return patch;
    }

    private static void ReorderSiblings()
    {
        var oldI = Index(["R"], ("R", ["a", "b", "c"]));
        var newI = Index(["R"], ("R", ["c", "b", "a"]));
        var patch = PatchOrThrow(oldI, newI, "reorder");
        Assert(patch.Roots is null, "reorder: roots unchanged");
        Assert(patch.Parents.Count == 1 && patch.Parents[0].ParentId == "R", "reorder: only R dirty");
        Assert(patch.Parents[0].ChildIds.SequenceEqual(["c", "b", "a"]), "reorder: R's new child list");
    }

    private static void InsertChild()
    {
        var oldI = Index(["R"], ("R", ["a", "b"]));
        var newI = Index(["R"], ("R", ["a", "x", "b"]));
        var patch = PatchOrThrow(oldI, newI, "insert");
        Assert(patch.Parents.Single().ChildIds.SequenceEqual(["a", "x", "b"]), "insert: R gains x");
    }

    private static void RemoveChild()
    {
        var oldI = Index(["R"], ("R", ["a", "b", "c"]));
        var newI = Index(["R"], ("R", ["a", "c"]));
        var patch = PatchOrThrow(oldI, newI, "remove");
        Assert(patch.Parents.Single().ChildIds.SequenceEqual(["a", "c"]), "remove: b dropped from R");
    }

    private static void Reparent()
    {
        var oldI = Index(["R"], ("R", ["P1", "P2"]), ("P1", ["x"]));
        var newI = Index(["R"], ("R", ["P1", "P2"]), ("P2", ["x"]));
        var patch = PatchOrThrow(oldI, newI, "reparent");
        // P1 lost its only child (→ empty list), P2 gained it.
        var byParent = patch.Parents.ToDictionary(p => p.ParentId, p => p.ChildIds);
        Assert(byParent.ContainsKey("P1") && byParent["P1"].Count == 0, "reparent: P1 cleared");
        Assert(byParent.ContainsKey("P2") && byParent["P2"].SequenceEqual(["x"]), "reparent: P2 gains x");
        Assert(patch.Roots is null, "reparent: roots unchanged");
    }

    private static void RootsReordered()
    {
        var oldI = Index(["A", "B"]);
        var newI = Index(["B", "A"]);
        var patch = PatchOrThrow(oldI, newI, "roots");
        Assert(patch.Roots is not null && patch.Roots.SequenceEqual(["B", "A"]), "roots: new root order shipped");
    }

    private static void FirstChildAndLostAllChildren()
    {
        // A parent gains its FIRST child (absent from old index) and another loses its LAST.
        var oldI = Index(["R"], ("R", ["P", "Q"]), ("Q", ["y"]));
        var newI = Index(["R"], ("R", ["P", "Q"]), ("P", ["x"]));
        var patch = PatchOrThrow(oldI, newI, "first/last child");
        var byParent = patch.Parents.ToDictionary(p => p.ParentId, p => p.ChildIds);
        Assert(byParent["P"].SequenceEqual(["x"]), "P gains its first child");
        Assert(byParent["Q"].Count == 0, "Q loses its last child");
    }

    private static void FallbackWhenTooManyDirtyParents()
    {
        // 70 dirty parents (> old 64 cap and >25% dirty) whose child subtrees are unchanged: the patch ships only the
        // 70 parents' direct child lists and omits all 1400 unchanged leaves, so it is far smaller than the full order.
        var oldChildren = new (string, string[])[70];
        var newChildren = new (string, string[])[70];
        var leavesByParent = new (string, string[])[70 * 2];
        var roots = new string[70];
        for (var i = 0; i < 70; i++)
        {
            var pid = $"parent-node-{i:D3}";
            roots[i] = pid;
            var a = $"child-a-{i:D3}";
            var b = $"child-b-{i:D3}";
            oldChildren[i] = (pid, [a, b]);
            newChildren[i] = (pid, [b, a]);
            leavesByParent[i * 2] = (a, Enumerable.Range(0, 10).Select(k => $"leaf-{i:D3}-{k:D2}").ToArray());
            leavesByParent[i * 2 + 1] = (b, Enumerable.Range(0, 10).Select(k => $"leaf-b-{i:D3}-{k:D2}").ToArray());
        }

        var oldI = Index(roots, oldChildren.Concat(leavesByParent).ToArray());
        var newI = Index(roots, newChildren.Concat(leavesByParent).ToArray());
        var newOrder = Flatten(newI);
        var patch = SceneOrderDiff.TryComputePatch(oldI, newI, newOrder);
        Assert(patch is not null, "70 dirty parents with smaller patch → emit patch");
        Assert(ApplyPatch(oldI, patch!).SequenceEqual(newOrder), "70 dirty parents patch replays to exact new order");
    }

    private static void FallbackWhenPatchNotSmallerOrSelfCheckFails()
    {
        // Self-check passes (removed subtrees never re-flatten), but shipping 30 cleared parent entries plus the
        // cleared root costs far more JSON bytes than the tiny remaining full order ["r"] → full-array fallback.
        var removedParents = Enumerable.Range(0, 30).Select(i => $"removed-parent-with-long-id-{i:D3}").ToArray();
        var oldChildren = new List<(string, string[])> { ("r", removedParents) };
        foreach (var pid in removedParents)
        {
            oldChildren.Add((pid, ["leaf"]));
        }

        var oldI = Index(["r"], oldChildren.ToArray());
        var newI = Index(["r"], ("r", []));
        Assert(SceneOrderDiff.TryComputePatch(oldI, newI, Flatten(newI)) is null,
            "self-verified patch larger than full array → full-array fallback");

        // CPU guard: >512 dirty parents skip patching even if the patch might otherwise be compact.
        var manyOld = new (string, string[])[600];
        var manyNew = new (string, string[])[600];
        var manyRoots = new string[600];
        for (var i = 0; i < 600; i++)
        {
            manyRoots[i] = $"p{i:D4}";
            manyOld[i] = (manyRoots[i], [$"a{i:D4}", $"b{i:D4}"]);
            manyNew[i] = (manyRoots[i], [$"b{i:D4}", $"a{i:D4}"]);
        }

        var capOld = Index(manyRoots, manyOld);
        var capNew = Index(manyRoots, manyNew);
        Assert(SceneOrderDiff.TryComputePatch(capOld, capNew, Flatten(capNew)) is null,
            "dirty parents above 512 CPU guard → full-array fallback");

        // Self-check failure (newOrder does not match what the patch reconstructs from oldIndex) → null.
        var smallOld = Index(["R"], ("R", ["a", "b"]));
        var smallNew = Index(["R"], ("R", ["b", "a"]));
        Assert(SceneOrderDiff.TryComputePatch(smallOld, smallNew, ["R", "wrong"]) is null,
            "self-check mismatch → full-array fallback");
    }

    private static void NoChangeYieldsEmptyPatch()
    {
        var idx = Index(["R"], ("R", ["a", "b"]));
        var (patch, dirty) = SceneOrderDiff.BuildPatch(idx, idx);
        Assert(dirty == 0 && patch.Parents.Count == 0 && patch.Roots is null, "no structural change → empty patch");
    }

    private static void Assert(bool condition, string label)
    {
        if (!condition)
        {
            throw new Exception($"SceneOrderDiffTests failed: {label}.");
        }
    }
}

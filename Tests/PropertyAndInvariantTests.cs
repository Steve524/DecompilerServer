using DecompilerServer;
using DecompilerServer.Services;
using FsCheck;

namespace Tests;

public class PropertyAndInvariantTests
{
    [Fact]
    public void BoundedCache_NeverExceedsEntryOrByteCaps_AndClearResetsState()
    {
        var opGen =
            from key in Gen.Choose(0, 31)
            from size in Gen.Choose(1, 600)
            select (key, size);

        var property = Prop.ForAll(
            Arb.From(Gen.Choose(1, 16)),
            Arb.From(Gen.Choose(128, 4096)),
            Arb.From(Gen.NonEmptyListOf(opGen)),
            (maxEntries, maxBytes, operations) =>
            {
                var cache = new BoundedCache<int, byte[]>(maxEntries, maxBytes, value => value.Length);
                foreach (var (key, size) in operations)
                {
                    var payload = new byte[size];
                    var added = cache.TryAdd(key, payload);
                    if (cache.Count > maxEntries || cache.Bytes > maxBytes || cache.Bytes < 0)
                        return false;
                    if (added && (!cache.TryGetValue(key, out var hit) || !ReferenceEquals(hit, payload)))
                        return false;
                }

                // An in-budget entry must be retained and retrievable.
                var probe = new byte[1];
                if (!cache.TryAdd(-1, probe) || !cache.TryGetValue(-1, out var probeHit) || !ReferenceEquals(probeHit, probe))
                    return false;

                cache.Clear();
                return cache.Count == 0 && cache.Bytes == 0;
            });

        Check.QuickThrowOnFailure(property);
    }

    [Fact]
    public void MemberResolver_TryGetMvid_RoundTripsCanonicalIds_AndRejectsMutations()
    {
        var hexChar = Gen.Elements("0123456789abcdefABCDEF".ToCharArray());
        var kindChar = Gen.Elements('T', 'M', 'P', 'F', 'E');
        var canonicalGen =
            from mvidChars in Gen.ArrayOf(32, hexChar)
            from tokenChars in Gen.ArrayOf(8, hexChar)
            from kind in kindChar
            from mutatePos in Gen.Choose(0, 42)
            select (Mvid: new string(mvidChars), Token: new string(tokenChars), Kind: kind, MutatePos: mutatePos);

        var prop = Prop.ForAll(Arb.From(canonicalGen), tuple =>
        {
            var id = $"{tuple.Mvid}:{tuple.Token}:{tuple.Kind}";
            if (!MemberResolver.TryGetMvid(id, out var extracted) || !string.Equals(extracted, tuple.Mvid, StringComparison.Ordinal))
                return false;

            // Mutate any single position to an invalid character ('Z' is never hex, colon, or kind)
            var mutated = id.ToCharArray();
            mutated[tuple.MutatePos] = 'Z';
            if (MemberResolver.TryGetMvid(new string(mutated), out _))
                return false;

            // Truncating or extending must also reject
            return !MemberResolver.TryGetMvid(id[..^1], out _)
                && !MemberResolver.TryGetMvid(id + "0", out _);
        });
        Check.QuickThrowOnFailure(prop);
    }

    [Fact]
    public void PlanChunking_AlwaysTerminates_RespectsTargetSizeAndOverlap_AndCoversAllLines()
    {
        var inputGen =
            from totalLines in Gen.Choose(1, 5000)
            from targetLines in Gen.Choose(1, 500)
            from overlap in Gen.Choose(0, 600)
            select (totalLines, targetLines, overlap);

        var property = Prop.ForAll(Arb.From(inputGen), tuple =>
        {
            var (totalLines, targetLines, overlap) = tuple;
            var chunks = PlanChunkingTool.ComputeChunks(totalLines, targetLines, overlap, 80);

            if (chunks.Length == 0 || chunks[0].StartLine != 1 || chunks[^1].EndLine != totalLines)
                return false;

            for (var i = 0; i < chunks.Length; i++)
            {
                var len = chunks[i].EndLine - chunks[i].StartLine + 1;
                if (chunks[i].StartLine < 1 || chunks[i].EndLine > totalLines || len < 1 || len > targetLines)
                    return false;
                if (i < chunks.Length - 1 && len != targetLines)
                    return false;
                if (i > 0 && (chunks[i].StartLine <= chunks[i - 1].StartLine || chunks[i].StartLine > chunks[i - 1].EndLine + 1))
                    return false;
            }

            return true;
        });

        Check.QuickThrowOnFailure(property);
    }
}

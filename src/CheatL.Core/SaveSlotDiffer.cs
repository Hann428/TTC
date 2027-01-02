namespace CheatL.Core.SaveFiles;

public enum SlotChange { Modified, Added, Removed }
public sealed record SlotDifference(string Path,SlotChange Change,SaveFieldNode? Before,SaveFieldNode? After,decimal? Delta,int Priority);

public static class SaveSlotDiffer
{
    static bool Has(string path,string key)=>path.Contains(key,StringComparison.OrdinalIgnoreCase);
    static bool Noise(string path,string key) =>
        Has(path,"timestamp") || Has(path,"randomseed") || Has(path,"random_seed") ||
        Has(path,"rngseed") || key.Equals("seed",StringComparison.OrdinalIgnoreCase) || Has(path,"lastsaved")
        || Has(path,"camera") && (Has(path,"position") || Has(path,"rotation") || Has(path,"coord")
            || key.ToLowerInvariant() is "x" or "y" or "z" or "pitch" or "yaw");

    static void Walk(IReadOnlyList<SaveFieldNode> nodes,Action<SaveFieldNode> visit)
    {
        int count=0;
        void Descend(IReadOnlyList<SaveFieldNode> list,int depth)
        {
            if (depth>256) throw new InvalidDataException("存档层次过深。");
            for (int i=0;i<list.Count;i++)
            {
                if (++count>1000000) throw new InvalidDataException("存档项太多。");
                var n=list[i];
                if (n.Children.Count==0) visit(n); else Descend(n.Children,depth+1);
            }
        }
        Descend(nodes,0);
    }

    public static IReadOnlyList<SlotDifference> Compare(IReadOnlyList<SaveFieldNode> before,IReadOnlyList<SaveFieldNode> after)
    {
        // A null value marks a path already consumed by the second tree. Keep the key
        // so a duplicate is still rejected, without a second hash table for all paths.
        var index=new Dictionary<string,SaveFieldNode?>(Math.Min(before.Count,200000),StringComparer.Ordinal);
        var result=new List<SlotDifference>();
        void Add(SaveFieldNode? a,SaveFieldNode? b)
        {
            var n=a ?? b!;
            if (Noise(n.Path,n.DisplayKey)) return;
            decimal? delta = a != null && b != null && a.ValueType == b.ValueType
                ? FilteredSaveBatch.Difference(a.RawValue, b.RawValue) : null;
            int priority=(Has(n.Path,"player") || Has(n.Path,"hero") ? 8 : 0) +
                (delta is not null and not 0 ? 4 : 0) + (a?.CanEdit==true ? 2 : 0) +
                (Has(n.DisplayKey,"health") || Has(n.DisplayKey,"money") || Has(n.DisplayKey,"gold") ? 1 : 0);
            result.Add(new(n.Path,a==null?SlotChange.Added:b==null?SlotChange.Removed:SlotChange.Modified,a,b,delta,priority));
        }
        Walk(before,n=>{if (!index.TryAdd(n.Path,n)) throw new InvalidDataException("原档有重名项。");});
        Walk(after,n=>{
            ref var slot = ref System.Runtime.InteropServices.CollectionsMarshal.GetValueRefOrAddDefault(index,n.Path,out bool known);
            var previous = slot;
            slot = null;
            if (!known) Add(null,n);
            else if (previous == null) throw new InvalidDataException("对照档有重名项。");
            else if (previous.RawValue!=n.RawValue || previous.ValueType!=n.ValueType) Add(previous,n);
        });
        foreach (var n in index.Values) if (n != null) Add(n,null);
        result.Sort((x,y)=>x.Priority!=y.Priority ? y.Priority.CompareTo(x.Priority) : string.CompareOrdinal(x.Path,y.Path));
        return result;
    }

    public static IReadOnlyList<SlotDifference> Compare(SaveDocument before, SaveDocument after)
    {
        if (after.Format != before.Format || before.Format == SaveFormat.Unknown ||
            before.ClassName != after.ClassName || after.Fields.Count == 0 || before.Fields.Count == 0)
            throw new InvalidDataException("两份存档快照的格式、结构或存档类不一致，无法对比。");
        return Compare(before.Fields, after.Fields);
    }

    public static IReadOnlyList<SlotDifference> Compare(SaveDocument current,string peer)
    {
        if (!current.Snapshot.Matches(SaveFormatDetector.ReadSnapshot(current.FilePath)))
            throw new IOException("原档已变化，请重新打开。");
        if (current.Format==SaveFormat.Sqlite && current.Snapshot.Journal==null && SqliteSaveReader.HasSidecar(current.FilePath))
            throw SqliteJournal.Bad();
        current.Snapshot.Journal?.Verify(current.FilePath);
        var other=SaveFormatDetector.Open(peer);
        if (other.Format!=current.Format || current.Format==SaveFormat.Unknown ||
            current.ClassName!=other.ClassName || other.Fields.Count==0 || current.Fields.Count==0)
            throw new InvalidDataException("请选择相同游戏的另一个存档。");
        return Compare(current.Fields,other.Fields);
    }
}

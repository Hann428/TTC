namespace CheatL.Core;

// Cross-game presentation/action protocol. A scalar stack and a resource-array adapter
// share these contracts, but choose their own validated execution mechanism.
public sealed record OwnedItem(string Key,string Name,string ResourceId,int Quantity,int Tier,
    bool CanEditQuantity,string Note,int Maximum = -1,bool Cursed = false,bool CanDecrease = true,AttributeMeaning? Meaning = null,
    string LocalizedName = "",string NameSource = "",bool EnforceMaximum = true,string QuantityGroup = "");
public sealed record OwnedInventory(string Identity,IReadOnlyList<OwnedItem> Items,bool Complete,string Message,bool CanApply = false,
    string EditConditions = "");
public sealed record ItemQuantityRequest(string RequestId,long StartTicks,string Identity,string ItemKey,
    int ExpectedQuantity,int TargetQuantity,bool UserInitiated = false,string ResourceId = "",int? ExpectedGroupQuantity = null);
public sealed record ItemQuantityResult(string RequestId,bool Attempted,int ConfirmedDelta,int? ObservedQuantity,
    bool Verified,string Message,bool OutcomeUnknown = false);

public static class ItemQuantityPolicy
{
    public static ItemQuantityResult? MatchingResult(ItemQuantityRequest request, ItemQuantityResult? result)
        => result != null && result.RequestId == request.RequestId ? result : null;

    // Display grouping does not make Resource instances interchangeable. Actions
    // still address one owned resource and retain its increase/removal policy.
    public static IReadOnlyList<OwnedItem> DisplayGroup(OwnedInventory current,OwnedItem item)
    {
        if(item.QuantityGroup.Length==0 || item.Cursed)return [item];
        var group=current.Items.Where(i=>i.QuantityGroup==item.QuantityGroup).OrderBy(i=>i.Key,StringComparer.Ordinal).ToArray();
        return CompatibleGroup(group,item)?group:[item];
    }
    static bool CompatibleGroup(IEnumerable<OwnedItem> group,OwnedItem item)
        => group.All(member=>!member.Cursed&&member.ResourceId==item.ResourceId&&member.Tier==item.Tier);

    public static IReadOnlyList<IReadOnlyList<OwnedItem>> DisplayGroups(OwnedInventory current)
    {
        var buckets=new Dictionary<string,List<OwnedItem>>(StringComparer.Ordinal);
        foreach (var item in current.Items)
        {
            if (item.QuantityGroup.Length==0)continue;
            if (!buckets.TryGetValue(item.QuantityGroup,out var bucket))
                buckets.Add(item.QuantityGroup,bucket=[]);
            bucket.Add(item);
        }

        var merged=new Dictionary<string,OwnedItem[]>(StringComparer.Ordinal);
        foreach (var (name,members) in buckets)
            if (CompatibleGroup(members,members[0]))
                merged.Add(name,members.OrderBy(item=>item.Key,StringComparer.Ordinal).ToArray());

        var groups=new List<IReadOnlyList<OwnedItem>>();
        var seen=new HashSet<string>(StringComparer.Ordinal);
        // Keep each group's first display position even when its lowest key is later in the inventory.
        foreach (var item in current.Items)
        {
            if (merged.TryGetValue(item.QuantityGroup,out var group))
            {
                if (seen.Add(group[0].Key))groups.Add(group);
            }
            else if (seen.Add(item.Key))groups.Add([item]);
        }
        return groups;
    }

    public static string? Validate(ItemQuantityRequest request,OwnedInventory current)
    {
        if(!request.UserInitiated || !Guid.TryParseExact(request.RequestId,"N",out _))return "需要本次显式应用，不能自动修改数量。";
        if(!current.Complete || current.Identity!=EngineIdentity.Player(request.Identity))return "当前局背包身份未确认。";
        var item=current.Items.SingleOrDefault(i=>i.Key==request.ItemKey);
        if(item==null || !item.CanEditQuantity)return "这件道具当前不可修改数量；请核对当前游戏的道具支持范围。";
        if(request.ResourceId.Length>0 && request.ResourceId!=item.ResourceId)return "道具资源身份已变化。";
        if(item.Quantity!=request.ExpectedQuantity || item.Quantity<1)return "实读数量已变化，请核对后重新输入。";
        var group=DisplayGroup(current,item);
        if((group.Count>1 || request.ExpectedGroupQuantity!=null) && request.ExpectedGroupQuantity!=group.Sum(i=>(long)i.Quantity))
            return "同款道具的合计数量已变化，请核对后重新输入。";
        long delta=(long)request.TargetQuantity-item.Quantity;
        if(delta==0 || Math.Abs(delta)>10 || request.TargetQuantity is <0 or >9999)return "目标须与当前不同且不小于0，每次最多增减10件，总数最多9999；0表示移除。";
        if(delta<0 && !item.CanDecrease)return "这件道具暂不能减少："+item.Note;
        long otherInstances=current.Items.Where(i=>i.ResourceId==item.ResourceId && i.Key!=item.Key).Sum(i=>(long)i.Quantity);
        if(delta>0 && item.EnforceMaximum && item.Maximum>=0 && request.TargetQuantity+otherInstances>item.Maximum)return "目标超过当前适配器允许的数量上限（包含其他变体）。";
        if(!current.CanApply)return "当前场景不支持修改道具数量，请查看游戏适配提示。";
        return null;
    }
}

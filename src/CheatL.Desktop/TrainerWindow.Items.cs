using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using CheatL.Core;
namespace CheatL.Desktop;

public sealed class InventoryRow : INotifyPropertyChanged
{
    public event PropertyChangedEventHandler? PropertyChanged;
    public OwnedItem Item {get;private set;}
    IReadOnlyList<OwnedItem> sources;
    public string Key=>Item.Key;
    public int SlotOrder { get; internal set; }
    public string Name=>string.IsNullOrWhiteSpace(Item.LocalizedName)?Item.Name:Item.LocalizedName;
    public string PlayerName => PlayerCopy.Clean(Name);
    public string PlayerDetail
    {
        get
        {
            bool isZh = PanelLanguage.Current.Code.StartsWith("zh", StringComparison.OrdinalIgnoreCase);
            if (isZh
                && !string.IsNullOrWhiteSpace(Item.NameSource)
                && !PlayerCopy.IsTechnical(Item.NameSource)
                && !Item.NameSource.StartsWith("未匹配", StringComparison.Ordinal))
            {
                if (!CanApply) return $"{Item.NameSource} · {PanelLanguage.Current["Trainer.ReadOnly"]}";
                return Quantity == 0 ? $"{Item.NameSource} · 数量为 0（可直改）" : Item.NameSource;
            }
            if (CanApply && Quantity == 0)
                return isZh ? "数量为 0 · 填目标值点应用" : $"0 · {PanelLanguage.Current["Quick.ItemEdit"]}";
            return PanelLanguage.Current[CanApply ? "Quick.ItemEdit" : "Trainer.ReadOnly"];
        }
    }
    internal void RefreshLanguage()
    {
        PropertyChanged?.Invoke(this,new(nameof(PlayerName)));
        PropertyChanged?.Invoke(this,new(nameof(PlayerDetail)));
        PropertyChanged?.Invoke(this,new(nameof(ApplyButtonHint)));
    }
    public string ApplyButtonHint => PanelLanguage.Current[Item.Tier < 0 ? "Trainer.DirectQuantityHint" : "Trainer.QuantityHint"];
    public string LimitHint=>Item.Maximum<0?"":Item.EnforceMaximum?$"数量上限 {Item.Maximum}":Item.Tier<0?$"游戏堆叠上限 {Item.Maximum} · 超出上限可能被游戏裁剪":$"正常获取上限 {Item.Maximum} · 可超限修改，效果待核对";
    public string GroupHint=>sources.Count<2?"":$"合计 {Quantity} 件（{sources.Count} 份资源）"+(sources.Any(i=>!i.CanDecrease)?" · 可增加，减少待核验":" · 按副本核对增减");
    public string QuantityHint=>string.Join("\n",new[]{GroupHint,LimitHint}.Where(s=>s.Length>0));
    public bool HasQuantityHint=>QuantityHint.Length>0;
    string DisplayResourceTag => Item.Tier < 0 && Item.ResourceId.Length > 32 ? Item.Key : Item.ResourceId;
    public string Note=>Item.Name+" · "+DisplayResourceTag+"\n"+GroupHint+(sources.Count>1?"\n增加使用已持有的首份普通资源，其余副本保留；没有合并或替换效果对象。":"")+"\n"+LimitHint+"\n"+Item.Note+(Item.NameSource.Length==0?"":"\n"+Item.NameSource)+"\n"+FeatureVocabulary.Details(Item.Meaning??FeatureVocabulary.OwnedQuantity)+"\n在数值框按F1可查看说明。";
    public string MeaningDetails=>Name+"\n"+Note;
    public string Detail => Item.Tier < 0
        ? (Item.LocalizedName.Length == 0 || string.Equals(Item.LocalizedName, Item.Name, StringComparison.Ordinal) ? "" : Item.Name + " · ") + (Item.NameSource.Length > 0 ? Item.NameSource + " · " : "") + DisplayResourceTag
        : (Item.LocalizedName.Length == 0 ? "" : Item.Name + " · ") + $"{Item.ResourceId} · 品质 {Item.Tier + 1}" + (Item.Cursed ? " · 诅咒变体" : "") + (Item.NameSource.StartsWith("未匹配", StringComparison.Ordinal) ? " · 译名未匹配" : "");
    public int Quantity=>sources.Sum(i=>i.Quantity);
    public int NonZeroRank => Quantity > 0 ? 0 : 1;
    string target, currentText;
    bool targetEdited;
    public string Target
    {
        get=>target;
        set
        {
            if (target==value)return;
            SetTarget(value,edited:true);
        }
    }
    public bool HasDraft=>targetEdited&&target!=currentText;
    internal bool HasStalePreview=>!targetEdited&&target!=currentText;
    public bool CanApply {get;private set;}
    public InventoryRow(OwnedItem item){Item=item;sources=[item];target=currentText=item.Quantity.ToString();}
    public void Update(IReadOnlyList<OwnedItem> items,bool enabled,bool preservePreview=false)
    {
        bool canApply=enabled&&items.All(i=>i.CanEditQuantity);
        if (CanApply==canApply && SameItems(items))
        {
            if (target==currentText)targetEdited=false;
            else if (!preservePreview && HasStalePreview)ResetTarget();
            return;
        }

        bool sameStorage=sources.Select(StorageIdentity).SequenceEqual(items.Select(StorageIdentity));
        bool changedQuantity=!sources.Select(i=>i.Quantity).SequenceEqual(items.Select(i=>i.Quantity));
        sources=items;
        Item=items[0];
        CanApply=canApply;
        currentText=Quantity.ToString();
        if (!sameStorage || (!preservePreview && (changedQuantity || !targetEdited)))
            target=currentText;
        if (target==currentText)targetEdited=false;
        PropertyChanged?.Invoke(this,new(""));
    }
    bool SameItems(IReadOnlyList<OwnedItem> items)
    {
        if (ReferenceEquals(sources,items))return true;
        if (sources.Count!=items.Count)return false;
        for (int index=0;index<items.Count;index++)
        {
            var before=sources[index];
            var after=items[index];
            if (before==after)continue;
            if (before.Meaning is not {} previous || after.Meaning is not {} next
                || (before with {Meaning=next})!=after
                || (previous with {ImpactScopes=next.ImpactScopes})!=next
                || !(previous.ImpactScopes??[]).SequenceEqual(next.ImpactScopes??[],StringComparer.Ordinal))
                return false;
        }
        return true;
    }
    static (string Key, string Resource, string Group, int Tier, bool Cursed) StorageIdentity(OwnedItem item) =>
        (item.Key,item.ResourceId,item.QuantityGroup,item.Tier,item.Cursed);
    internal void ResetTarget()=>SetTarget(currentText,edited:false);
    void SetTarget(string value,bool edited)
    {
        target=value;
        targetEdited=edited;
        PropertyChanged?.Invoke(this,new(nameof(Target)));
        PropertyChanged?.Invoke(this,new(nameof(HasDraft)));
    }
    public void Disable()
    {
        if (!CanApply)return;
        CanApply=false;
        PropertyChanged?.Invoke(this,new(nameof(PlayerDetail)));
        PropertyChanged?.Invoke(this,new(nameof(CanApply)));
    }
    public TrainerAction? QuantityAction()
    {
        int maxAllowed = Item.Tier < 0 ? int.MaxValue : 9999;
        if (!int.TryParse(Target, out int total) || total < 0 || total > maxAllowed) return null;
        if (Item.Tier < 0)
            return new(Key, total.ToString(), "apply-inventory-field", Item.Quantity, null) { StorageBinding = Item.ResourceId };
        long desired = (long)Item.Quantity + total - Quantity;
        return desired is < 0 or > 9999 ? null : new(Key, desired.ToString(), "quantity-item", Item.Quantity, Item.QuantityGroup.Length == 0 ? null : Quantity);
    }
}

public partial class TrainerWindow
{
    readonly ObservableCollection<InventoryRow> inventoryRows=[];
    ICollectionView? inventoryView;
    bool byQuantity, orderPending, hideZeroItems;
    string[] itemSearchTokens=[];
    string inventoryIdentity="";
    string inventoryConditions="";
    bool inventoryVerified;
    bool directFieldInventory;
    string directInventoryPlayerId="";
    PanelLanguage.Fragment InventorySummary => inventoryVerified
        ? new("Trainer.InventoryVerified", inventoryRows.Count)
        : inventoryRows.Count > 0 ? new("Trainer.InventoryPrevious", inventoryRows.Count) : new("Trainer.InventoryUnknown");
    bool itemView;
    readonly List<string> recentItems=[];
    internal bool ShowingItems=>itemView;
    internal IReadOnlyList<InventoryRow> InventoryRows=>inventoryRows;
    internal IReadOnlyList<InventoryRow> VisibleInventoryRows =>
        inventoryView == null ? inventoryRows : inventoryView.Cast<InventoryRow>().ToArray();

    void EnsureInventoryView()
    {
        if (inventoryView != null) return;
        inventoryView = CollectionViewSource.GetDefaultView(inventoryRows);
        inventoryView.Filter = MatchesInventorySearch;
        SetItemOrder();
        OwnedItems.ItemsSource = inventoryView;
        OwnedItems.LostKeyboardFocus += (_,_) =>
        {
            if (orderPending) Dispatcher.InvokeAsync(RefreshItemOrder);
        };
    }

    // Keep the adapter's slot order separate from the recent-action list. Sorting
    // touches only the view, never the source keys, quantity requests or drafts.
    void RefreshItemOrder()
    {
        if (!orderPending || OwnedItems.IsKeyboardFocusWithin) return;
        orderPending=false;
        inventoryView!.Refresh();
        UpdateInventorySearchChrome();
    }

    void SetItemOrder()
    {
        orderPending=false;
        using (inventoryView!.DeferRefresh())
        {
            var order=inventoryView.SortDescriptions;
            order.Clear();
            if (byQuantity) order.Add(new(nameof(InventoryRow.Quantity),ListSortDirection.Descending));
            else order.Add(new(nameof(InventoryRow.NonZeroRank),ListSortDirection.Ascending));
            order.Add(new(nameof(InventoryRow.SlotOrder),ListSortDirection.Ascending));
        }
    }

    void ItemOrder_Click(object sender,RoutedEventArgs e)
    {
        EnsureInventoryView();
        byQuantity=!byQuantity;
        SetItemOrder();
        PanelLanguage.Bind(ItemOrder,Button.ContentProperty,byQuantity ? "Quick.ByQuantity" : "Quick.BySlot");
        PanelLanguage.Bind(ItemOrder,ToolTipProperty,byQuantity ? "Quick.RestoreSlots" : "Quick.MoreFirst");
        UpdateInventorySearchChrome();
    }

    bool MatchesInventorySearch(object obj)
    {
        if (obj is not InventoryRow row) return false;
        // Searching by name/value always surfaces matching named zero-quantity items; HideZeroItems applies when browsing unfiltered.
        if (itemSearchTokens.Length == 0)
            return !hideZeroItems || row.Quantity > 0;
        foreach (string token in itemSearchTokens)
        {
            bool hit = row.Name.Contains(token, StringComparison.OrdinalIgnoreCase)
                || row.Item.Name.Contains(token, StringComparison.OrdinalIgnoreCase)
                || row.Item.LocalizedName.Contains(token, StringComparison.OrdinalIgnoreCase)
                || row.Key.Contains(token, StringComparison.OrdinalIgnoreCase)
                || row.Detail.Contains(token, StringComparison.OrdinalIgnoreCase)
                || row.Item.ResourceId.Contains(token, StringComparison.OrdinalIgnoreCase)
                || row.Item.NameSource.Contains(token, StringComparison.OrdinalIgnoreCase)
                || row.Quantity.ToString().Contains(token, StringComparison.OrdinalIgnoreCase);
            if (!hit) return false;
        }
        return true;
    }

    void HideZeroItems_Click(object sender, RoutedEventArgs e)
    {
        EnsureInventoryView();
        hideZeroItems = HideZeroItems?.IsChecked == true;
        inventoryView!.Refresh();
        UpdateInventorySearchChrome();
    }

    void ApplyInventorySearchFilter()
    {
        EnsureInventoryView();
        string raw = ItemSearch?.Text ?? "";
        itemSearchTokens = raw.Split([' ', '\t', ',', '，', '、', ';', '；'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (ItemSearchClearButton != null)
            ItemSearchClearButton.Visibility = raw.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        inventoryView!.Refresh();
        UpdateInventorySearchChrome();
    }

    void UpdateInventorySearchChrome()
    {
        bool filtering = itemSearchTokens.Length > 0 || hideZeroItems;
        int matched = inventoryView == null ? inventoryRows.Count : inventoryView.Cast<object>().Count();
        if (ItemMatchCount != null)
        {
            ItemMatchCount.Visibility = filtering ? Visibility.Visible : Visibility.Collapsed;
            if (filtering)
                ItemMatchCount.Text = $"{matched} / {inventoryRows.Count}";
        }
        if (filtering && inventoryRows.Count > 0 && matched == 0)
        {
            PanelLanguage.Bind(EmptyInventory,TextBlock.TextProperty,"Quick.ItemMiss");
            EmptyInventory.Visibility = Visibility.Visible;
        }
        else if (inventoryRows.Count > 0)
        {
            EmptyInventory.Visibility = Visibility.Collapsed;
        }
    }

    void ItemSearch_Changed(object sender, TextChangedEventArgs e) => ApplyInventorySearchFilter();

    void ItemSearchClear_Click(object sender, RoutedEventArgs e)
    {
        if (HideZeroItems != null && HideZeroItems.IsChecked == true && string.IsNullOrEmpty(ItemSearch?.Text))
        {
            HideZeroItems.IsChecked = false;
            hideZeroItems = false;
            inventoryView?.Refresh();
            UpdateInventorySearchChrome();
            return;
        }
        if (ItemSearch == null) return;
        ItemSearch.Text = "";
        if (HideZeroItems != null && HideZeroItems.IsChecked == true)
        {
            HideZeroItems.IsChecked = false;
            hideZeroItems = false;
            inventoryView?.Refresh();
            UpdateInventorySearchChrome();
        }
        ItemSearch.Focus();
    }

    void ItemSearch_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape && ItemSearch != null && ItemSearch.Text.Length > 0)
        {
            e.Handled = true;
            ItemSearch.Text = "";
        }
    }

    internal void SetItemSearchQuery(string query)
    {
        if (ItemSearch != null) ItemSearch.Text = query ?? "";
        ApplyInventorySearchFilter();
    }
    internal static bool IsInventoryTopology(EngineAttribute field) =>
        field.Structure?.Topology is "inventory_item" or "rtti_inventory";

    internal static int InventoryContainerPriority(EngineAttribute field)
    {
        if (!IsInventoryTopology(field)) return 0;
        // Native ECS inventory items are already emitted in exact in-game bar & slot coordinate order; preserve that order!
        if (string.Equals(field.Structure?.Topology, "rtti_inventory", StringComparison.Ordinal))
            return 0;
        string group = (field.Group ?? "").ToLowerInvariant();
        string name = (field.Name ?? "").ToLowerInvariant();
        string label = (field.Label ?? "").ToLowerInvariant();
        if (group.Contains("共享仓库", StringComparison.Ordinal) || name.Contains("sharedstore", StringComparison.Ordinal)
            || name.Contains("warehouse", StringComparison.Ordinal) || name.Contains("depot", StringComparison.Ordinal))
            return 50;
        if (group.Contains("仓库", StringComparison.Ordinal) || name.Contains("store", StringComparison.Ordinal)
            || name.Contains("storage", StringComparison.Ordinal) || name.Contains("bank", StringComparison.Ordinal)
            || name.Contains("stash", StringComparison.Ordinal) || name.Contains("vault", StringComparison.Ordinal)
            || name.Contains("chest", StringComparison.Ordinal))
            return 40;
        if (group.Contains("卡牌", StringComparison.Ordinal) || name.Contains(".card", StringComparison.Ordinal))
            return 30;
        if (group.Contains("装备", StringComparison.Ordinal) || name.Contains("equip", StringComparison.Ordinal)
            || name.Contains("wear", StringComparison.Ordinal) || name.Contains("gear", StringComparison.Ordinal))
            return 20;
        if (group.Contains("快捷栏", StringComparison.Ordinal) || name.Contains("pocket", StringComparison.Ordinal)
            || name.Contains("hotbar", StringComparison.Ordinal) || name.Contains("quick", StringComparison.Ordinal)
            || name.Contains("belt", StringComparison.Ordinal))
            return 10;
        if (label.Contains("currency", StringComparison.Ordinal) || label.Contains("gold", StringComparison.Ordinal)
            || label.Contains("coin", StringComparison.Ordinal) || label.Contains("money", StringComparison.Ordinal))
            return -5;
        if (group.Contains("背包", StringComparison.Ordinal) || name.Contains("bag", StringComparison.Ordinal)
            || name.Contains("backpack", StringComparison.Ordinal) || name.Contains("inventory", StringComparison.Ordinal))
            return 0;
        return 15;
    }

    static readonly Dictionary<string, string> InventoryWordZh = new(StringComparer.OrdinalIgnoreCase)
    {
        ["currency"] = "货币", ["gold"] = "金币", ["coin"] = "硬币", ["coins"] = "硬币", ["money"] = "金钱",
        ["mushroom"] = "蘑菇", ["berry"] = "浆果", ["berries"] = "浆果", ["herb"] = "草药", ["permaherb"] = "永久草药",
        ["ironore"] = "铁矿石", ["ironlump"] = "铁块", ["iron"] = "铁", ["ore"] = "矿石", ["lump"] = "矿块",
        ["copper"] = "铜", ["bronze"] = "青铜", ["silver"] = "银", ["steel"] = "钢", ["coal"] = "煤炭",
        ["wood"] = "木材", ["log"] = "原木", ["logs"] = "原木", ["plank"] = "木板", ["stone"] = "石头", ["shiny"] = "闪亮",
        ["oak"] = "橡木", ["pine"] = "松木", ["maple"] = "枫木", ["birch"] = "桦木", ["willow"] = "柳木", ["yew"] = "紫杉",
        ["teak"] = "柚木", ["mahogany"] = "红木", ["redwood"] = "红杉", ["normal"] = "普通",
        ["tree"] = "树", ["stick"] = "树枝", ["twig"] = "细枝", ["branch"] = "枝条", ["bark"] = "树皮",
        ["flax"] = "亚麻", ["hemp"] = "麻", ["cotton"] = "棉花", ["wheat"] = "小麦", ["corn"] = "玉米",
        ["potato"] = "土豆", ["onion"] = "洋葱", ["carrot"] = "胡萝卜", ["cabbage"] = "卷心菜", ["tomato"] = "番茄",
        ["strawberry"] = "草莓", ["watermelon"] = "西瓜", ["pumpkin"] = "南瓜", ["garlic"] = "大蒜", ["rice"] = "水稻",
        ["lettuce"] = "生菜", ["sunflower"] = "向日葵", ["marigold"] = "万寿菊", ["nasturtium"] = "旱金莲",
        ["sugarcane"] = "甘蔗", ["stalk"] = "茎", ["grass"] = "草", ["vine"] = "藤", ["amber"] = "琥珀",
        ["bush"] = "丛", ["sighting"] = "观测", ["sightings"] = "观测", ["blessed"] = "祝福",
        ["bundle"] = "花束", ["handle"] = "柄", ["pole"] = "杆", ["scarecrow"] = "稻草人",
        ["bird"] = "鸟", ["nest"] = "巢", ["empty"] = "空", ["shell"] = "壳",
        ["bar"] = "锭", ["ingot"] = "锭", ["mithril"] = "秘银", ["adamant"] = "精金", ["dragon"] = "龙",
        ["shrimp"] = "虾", ["trout"] = "鳟鱼", ["salmon"] = "鲑鱼", ["lobster"] = "龙虾", ["crab"] = "蟹", ["shark"] = "鲨鱼",
        ["ash"] = "灰烬", ["ashes"] = "灰烬", ["charcoal"] = "木炭", ["sand"] = "沙子", ["glass"] = "玻璃", ["clay"] = "黏土", ["brick"] = "砖",
        ["burnt"] = "烤焦", ["roasted"] = "烤", ["dried"] = "干", ["fresh"] = "新鲜",
        ["shinystone"] = "闪亮石头", ["flint"] = "燧石", ["crystal"] = "水晶", ["gem"] = "宝石",
        ["meat"] = "肉", ["stringy"] = "韧", ["raw"] = "生", ["cooked"] = "熟", ["bread"] = "面包",
        ["apple"] = "苹果", ["fish"] = "鱼", ["cheese"] = "奶酪", ["honey"] = "蜂蜜", ["milk"] = "牛奶",
        ["egg"] = "蛋", ["water"] = "水", ["wine"] = "酒", ["beer"] = "啤酒", ["oil"] = "油", ["salt"] = "盐",
        ["feather"] = "羽毛", ["wing"] = "翅膀", ["wings"] = "翅膀", ["broken"] = "破损", ["brokenwings"] = "破损翅膀",
        ["blood"] = "血", ["stinger"] = "毒刺", ["fang"] = "獠牙", ["tusk"] = "獠牙", ["claw"] = "利爪",
        ["bone"] = "骨头", ["hide"] = "兽皮", ["leather"] = "皮革", ["pelt"] = "毛皮", ["fur"] = "皮毛",
        ["cloth"] = "布料", ["wool"] = "羊毛", ["rope"] = "绳子", ["thread"] = "丝线",
        ["worldmap"] = "世界地图", ["map"] = "地图", ["diary"] = "日记", ["note"] = "笔记", ["letter"] = "信件",
        ["book"] = "书", ["scroll"] = "卷轴", ["rune"] = "符文", ["key"] = "钥匙", ["lockpick"] = "开锁器",
        ["torch"] = "火把", ["bandage"] = "绷带", ["potion"] = "药水", ["elixir"] = "灵药", ["salve"] = "药膏",
        ["antidote"] = "解毒剂", ["poison"] = "毒药", ["bomb"] = "炸弹", ["trap"] = "陷阱",
        ["staff"] = "法杖", ["wand"] = "魔杖", ["rod"] = "权杖", ["flask"] = "药瓶", ["vial"] = "药瓶", ["spell"] = "法术",
        ["axe"] = "斧头", ["sword"] = "剑", ["dagger"] = "匕首", ["spear"] = "长矛", ["bow"] = "弓",
        ["sling"] = "投石索", ["shield"] = "盾", ["arrow"] = "箭", ["arrows"] = "箭", ["bolt"] = "弩箭",
        ["helmet"] = "头盔", ["armor"] = "护甲", ["boots"] = "靴子", ["gloves"] = "手套", ["ring"] = "戒指", ["amulet"] = "护符",
        ["head"] = "头部", ["body"] = "身体", ["arm"] = "手臂", ["leg"] = "腿部", ["skeleton"] = "骷髅", ["orc"] = "兽人", ["zombie"] = "僵尸",
        ["mind"] = "心智", ["strength"] = "力量", ["dex"] = "敏捷", ["dexterity"] = "敏捷", ["health"] = "生命", ["stamina"] = "体力",
        ["flower"] = "花", ["root"] = "根", ["leaf"] = "叶", ["seed"] = "种子", ["dust"] = "粉尘", ["shard"] = "碎片", ["essence"] = "精华",
        ["metal"] = "金属", ["metals"] = "金属", ["mineral"] = "矿物", ["minerals"] = "矿物",
        ["organic"] = "有机", ["organics"] = "有机物", ["matter"] = "物质", ["organicmatter"] = "有机物",
        ["polymer"] = "聚合物", ["polymers"] = "聚合物", ["enriched"] = "富集", ["alloy"] = "合金",
        ["titanium"] = "钛", ["silicon"] = "硅", ["carbon"] = "碳", ["uranium"] = "铀", ["scrap"] = "废料",
        ["plastic"] = "塑料", ["rubber"] = "橡胶", ["fabric"] = "织物", ["chemical"] = "化学品", ["acid"] = "酸液",
        ["food"] = "食物", ["meal"] = "餐食", ["feast"] = "大餐", ["soup"] = "汤", ["mush"] = "糊糊",
        ["ration"] = "口粮", ["dumplings"] = "饺子", ["coffee"] = "咖啡", ["tea"] = "茶",
        ["radiation"] = "辐射", ["filter"] = "过滤器", ["oxygen"] = "氧气", ["fuel"] = "燃料", ["battery"] = "电池",
        ["energy"] = "能量", ["power"] = "电力", ["plasma"] = "等离子", ["shield"] = "护盾",
        ["sample"] = "样本", ["samples"] = "样本", ["planetary"] = "行星", ["chip"] = "芯片", ["circuit"] = "电路",
        ["component"] = "零件", ["module"] = "模块", ["core"] = "核心", ["upgrade"] = "升级",
        ["repair"] = "修理", ["kit"] = "工具包", ["medkit"] = "医疗包", ["stim"] = "兴奋剂",
        ["suit"] = "防护服", ["pack"] = "背包", ["scanner"] = "扫描仪", ["flashlight"] = "手电筒",
        ["beacon"] = "信标", ["tower"] = "信号塔", ["pylon"] = "桥墩", ["bridge"] = "桥梁",
        ["sensor"] = "传感器", ["gravity"] = "重力", ["drill"] = "钻头", ["rock"] = "岩石",
        ["hook"] = "钩爪", ["long"] = "加长", ["wrench"] = "扳手", ["cable"] = "电缆", ["wire"] = "电线",
        ["ammo"] = "弹药", ["grenade"] = "手雷", ["turret"] = "炮塔", ["drone"] = "无人机",
        ["collectible"] = "收藏品", ["guitar"] = "吉他", ["dumbbells"] = "哑铃", ["damaged"] = "损坏",
        ["neutralizer"] = "中和器", ["polygonal"] = "多边形", ["unlocker"] = "解锁器", ["gym"] = "健身房",
        ["outpost"] = "前哨站", ["charge"] = "充能", ["recharge"] = "充能", ["recharger"] = "充能器",
        ["anomaly"] = "异常", ["farm"] = "农场", ["advanced"] = "高级", ["non"] = "非",
        ["automining"] = "自动采矿", ["autominig"] = "自动采矿", ["miner"] = "矿工", ["guard"] = "守卫",
        ["refiner"] = "精炼师", ["technician"] = "技师", ["video"] = "录像带", ["custom"] = "定制",
        ["qcore"] = "量子核心"
    };

    static readonly (string Prefix, string ZhTag)[] InventoryIdPrefixes =
    [
        ("bp_resource_", "资源"), ("bp_item_", ""), ("da_resource_", "资源"), ("da_item_", ""),
        ("resource_", "资源"), ("item_", ""), ("misc_", ""), ("material_", ""), ("mat_", ""), ("consumable_", ""),
        ("weapon_", "武器"), ("armor_", "护甲"), ("equip_", "装备"), ("potion_", "药水"),
        ("quest_", "任务"), ("key_", "钥匙"), ("relic_", "遗物"), ("card_", "卡牌"), ("tool_", "工具")
    ];

    internal static string LocalizedInventoryItemTitle(EngineAttribute field, string lang, Func<string, string?>? gameNameLookup = null)
    {
        string rawLabel = (field.Label ?? "").Trim();
        if (rawLabel.Length == 0 || string.Equals(rawLabel, field.Name, StringComparison.Ordinal))
            return TrainerFieldLocalization.LocalizedTitle(field, lang);

        // Preserve trailing display tags (e.g. " · 槽位 1", " · 格数", " · 耐久", " (#42)") while translating the base ID.
        string baseId = rawLabel;
        string suffix = "";
        int tagIdx = rawLabel.IndexOf(" · ", StringComparison.Ordinal);
        if (tagIdx > 0)
        {
            baseId = rawLabel[..tagIdx].Trim();
            suffix = rawLabel[tagIdx..];
        }
        else
        {
            int idParen = rawLabel.IndexOf(" (#", StringComparison.Ordinal);
            if (idParen > 0)
            {
                baseId = rawLabel[..idParen].Trim();
                suffix = rawLabel[idParen..];
            }
        }

        if (baseId.Length > 0 && gameNameLookup?.Invoke(baseId) is { Length: > 0 } officialLocalized)
            return officialLocalized + suffix;

        if (baseId.Any(static c => c is >= '\u3400' and <= '\u9fff'))
            return rawLabel;
        if (!lang.StartsWith("zh", StringComparison.OrdinalIgnoreCase))
            return rawLabel;

        string stripped = baseId;
        string categoryTag = "";
        foreach (var (prefix, zhTag) in InventoryIdPrefixes)
        {
            if (stripped.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) && stripped.Length > prefix.Length)
            {
                stripped = stripped[prefix.Length..];
                categoryTag = zhTag;
                break;
            }
        }
        if (stripped.EndsWith("_C", StringComparison.Ordinal) && stripped.Length > 2)
            stripped = stripped[..^2];
        if (TryLookupInventoryWordZh(stripped, out string exactZh))
            return (categoryTag.Length > 0 && !exactZh.Contains(categoryTag, StringComparison.Ordinal)
                ? $"{exactZh}（{categoryTag}）"
                : exactZh) + suffix;

        var parts = SplitItemIdentifierTokens(stripped);
        var translated = new List<string>(parts.Count);
        int zhHits = 0;
        for (int i = 0; i < parts.Count; )
        {
            // First try longest contiguous official game localization phrase (e.g. "Snape Grass" -> "活血草", "Sugarcane" -> "甘蔗").
            if (gameNameLookup != null)
            {
                string? officialSpan = null;
                int spanLen = 0;
                int maxSpan = Math.Min(parts.Count - i, 4);
                for (int len = maxSpan; len >= 1; len--)
                {
                    string spacedPhrase = string.Join(" ", parts.GetRange(i, len));
                    if (gameNameLookup(spacedPhrase) is { Length: > 0 } hit)
                    {
                        officialSpan = hit;
                        spanLen = len;
                        break;
                    }
                    if (len > 1)
                    {
                        string joinedPhrase = string.Concat(parts.GetRange(i, len));
                        if (gameNameLookup(joinedPhrase) is { Length: > 0 } hit2)
                        {
                            officialSpan = hit2;
                            spanLen = len;
                            break;
                        }
                    }
                }
                if (officialSpan != null)
                {
                    translated.Add(officialSpan);
                    zhHits += spanLen;
                    i += spanLen;
                    continue;
                }
            }
            if (i + 1 < parts.Count && TryLookupInventoryWordZh(parts[i] + parts[i + 1], out string pairZh))
            {
                translated.Add(pairZh);
                zhHits += 2;
                i += 2;
                continue;
            }
            string part = parts[i];
            if (TryLookupInventoryWordZh(part, out string zh))
            {
                translated.Add(zh);
                zhHits++;
            }
            else if (part.Length > 3 && part.EndsWith("s", StringComparison.OrdinalIgnoreCase)
                && TryLookupInventoryWordZh(part[..^1], out string singularZh))
            {
                translated.Add(singularZh);
                zhHits++;
            }
            else
            {
                translated.Add(part);
            }
            i++;
        }
        if (zhHits > 0)
        {
            string joined = zhHits == parts.Count ? string.Concat(translated) : string.Join(" · ", translated);
            return (categoryTag.Length > 0 && !joined.Contains(categoryTag, StringComparison.Ordinal)
                ? $"{joined}（{categoryTag}）"
                : joined) + suffix;
        }
        return (categoryTag.Length > 0 ? $"{stripped}（{categoryTag}）" : stripped) + suffix;
    }

    static bool TryLookupInventoryWordZh(string key, out string zh)
    {
        if (InventoryWordZh.TryGetValue(key, out string? localZh))
        {
            zh = localZh;
            return true;
        }
        return TrainerCatalog.TryLookupAssetWordZh(key, out zh);
    }

    static List<string> SplitItemIdentifierTokens(string raw)
    {
        var tokens = new List<string>();
        foreach (string seg in raw.Split(['_', '-', ' '], StringSplitOptions.RemoveEmptyEntries))
        {
            if (TryLookupInventoryWordZh(seg, out _)) { tokens.Add(seg); continue; }
            int start = 0;
            for (int i = 1; i < seg.Length; i++)
            {
                if (char.IsUpper(seg[i]) && char.IsLower(seg[i - 1]))
                {
                    tokens.Add(seg[start..i]);
                    start = i;
                }
            }
            tokens.Add(seg[start..]);
        }
        return tokens;
    }

    internal static string InventoryActionOwner(EngineSnapshot snapshot, string playerIdentity) =>
        $"{snapshot.ProcessId}:{snapshot.StartTicks}:{EngineIdentity.Player(playerIdentity)}";
    void Attributes_Click(object sender,RoutedEventArgs e)=>SelectOrdinaryTrainerTab(false);
    void Items_Click(object sender,RoutedEventArgs e)=>SelectOrdinaryTrainerTab(true);
    void SelectOrdinaryTrainerTab(bool showItems)
    {
        if (observedNumberOwner.Length > 0)
            consideredNumericCandidateDefault = true;
        ShowItems(showItems);
    }
    void BindInventorySummary()
    {
        if (directFieldInventory && inventoryVerified)
        {
            PanelLanguage.Bind(Summary,TextBlock.TextProperty,"Quick.Items",inventoryRows.Count);
            return;
        }
        InventorySummary.BindTo(Summary, TextBlock.TextProperty);
    }

    internal void ShowItems(bool show)
    {
        itemView=show;ManageView.Visibility=NumericCandidatesView.Visibility=Visibility.Collapsed;
        MainList.Visibility=show?Visibility.Collapsed:Visibility.Visible;ItemsView.Visibility=show?Visibility.Visible:Visibility.Collapsed;
        SyncCrossObjectVisibility();
        ManageButton.IsEnabled=!show;
        PanelLanguage.Bind(ManageButton,Button.ContentProperty,"Trainer.Manage");
        PanelLanguage.Bind(ModeHint, TextBlock.TextProperty, show ? "Trainer.EditQuantity" : "Trainer.AppliedFirst");
        StyleTrainerTabs(show ? ItemsTab : AttributesTab);
        dispatch(new("",show?"on":"off","inventory-view"));
        if(show)
        {
            Say(PanelLanguage.Current["Quick.ItemRule"]);
        }
        if (show) BindInventorySummary();
    }
    void StyleTrainerTabs(System.Windows.Controls.Button selected)
    {
        foreach (var tab in new[] { AttributesTab, ItemsTab, NumericCandidatesTab })
        {
            bool active = tab == selected;
            tab.SetResourceReference(Control.BackgroundProperty, active ? "ThemeSelected" : "ThemeRaised");
            tab.SetResourceReference(Control.ForegroundProperty, active ? "ThemeAccent" : "ThemeText");
        }
    }
    Func<string, string?>? gameItemNameLookup;
    internal void SetGameItemNameLookup(Func<string, string?>? lookup) => gameItemNameLookup = lookup;

    void RefreshInventory(EngineSnapshot? value,EnginePlayer? player,bool busy)
    {
        EnsureInventoryView();
        bool refreshOrder=false;
        void UpdateRow(InventoryRow row,int order,IReadOnlyList<OwnedItem> items,bool enabled,bool focused)
        {
            int before=row.Quantity;
            refreshOrder |= row.SlotOrder!=order;
            row.SlotOrder=order;
            row.Update(items,enabled,preservePreview:focused);
            // Do not reset the view on every snapshot. Text input can otherwise lose focus.
            refreshOrder |= (byQuantity || hideZeroItems || itemSearchTokens.Length > 0 || (before == 0) != (row.Quantity == 0)) && row.Quantity != before;
        }
        var inventory = value?.Inventory;
        var held = value?.Complete == true && inventory is { Complete: true } && player != null
            && inventory.Identity == EngineIdentity.Player(player.Identity) ? inventory : null;

        // Generic cross-game fallback: surface live guarded inventory/ammo/crafting containers (RTTI, Lua 5.3, etc.) directly in the Items tab!
        EnginePlayer? invPlayer = held == null && value?.Complete == true
            ? value.Players.FirstOrDefault(p =>
                string.Equals(p.Identity, "native:rtti-inventory", StringComparison.Ordinal)
                || p.Identity.EndsWith(":inventory", StringComparison.Ordinal)
                || p.Fields.Any(f => string.Equals(f.Structure?.Topology, "rtti_inventory", StringComparison.Ordinal)
                    || string.Equals(f.Structure?.Topology, "inventory_item", StringComparison.Ordinal)))
            : null;
        string current = invPlayer is { Fields.Count: > 0 } && value != null
            ? InventoryActionOwner(value, invPlayer.Identity)
            : (value != null && player != null ? InventoryActionOwner(value, player.Identity) : "");
        if (current != inventoryIdentity)
        {
            inventoryIdentity = current;
            inventoryRows.Clear();
            recentItems.Clear();
            inventoryConditions = "";
            if (ItemSearch != null && ItemSearch.Text.Length > 0)
                ItemSearch.Text = "";
        }
        if (invPlayer is { Fields.Count: > 0 } && value != null)
        {
            if (!directFieldInventory || !string.Equals(directInventoryPlayerId, invPlayer.Identity, StringComparison.Ordinal))
            {
                directFieldInventory = true;
                directInventoryPlayerId = invPlayer.Identity;
                inventoryRows.Clear();
                recentItems.Clear();
            }
            inventoryVerified = true;
            bool dedicatedInventoryPlayer =
                string.Equals(invPlayer.Identity, "native:rtti-inventory", StringComparison.Ordinal)
                || invPlayer.Identity.EndsWith(":inventory", StringComparison.Ordinal);
            var inventoryFields = dedicatedInventoryPlayer
                ? invPlayer.Fields
                : invPlayer.Fields.Where(IsInventoryTopology).ToArray();
            var syntheticItems = new List<OwnedItem>(inventoryFields.Count);
            string lang = PanelLanguage.Current.Code;
            foreach (var f in inventoryFields
                .Select((field, idx) => (Field: field, Index: idx))
                .OrderBy(x => InventoryContainerPriority(x.Field))
                .ThenBy(x => x.Index)
                .Select(x => x.Field))
            {
                if (!double.TryParse(f.Value, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double dq) || !double.IsFinite(dq))
                    continue;
                double scale = double.IsFinite(f.EditScale) && f.EditScale > 0 ? f.EditScale : 1.0;
                int qty = (int)Math.Round(dq * scale);
                string localized = LocalizedInventoryItemTitle(f, lang, gameItemNameLookup);
                int gameStackMax = int.TryParse(f.ObservedTotalValue, out int cfgMax) && cfgMax > 0 ? cfgMax : -1;
                syntheticItems.Add(new OwnedItem(
                    Key: f.Name,
                    Name: string.IsNullOrWhiteSpace(f.SourceName) ? f.Name : f.SourceName,
                    ResourceId: f.StorageBinding ?? f.Name,
                    Quantity: qty,
                    Tier: -1,
                    CanEditQuantity: TrainerCatalog.CanApply(value, f),
                    Note: f.Note,
                    Maximum: gameStackMax,
                    Cursed: false,
                    CanDecrease: true,
                    Meaning: null,
                    LocalizedName: localized,
                    NameSource: f.Group,
                    EnforceMaximum: false,
                    QuantityGroup: ""));
            }
            var focusedDirect = (Keyboard.FocusedElement as System.Windows.Controls.TextBox)?.DataContext as InventoryRow;
            var keepKeys = syntheticItems.Select(i => i.Key).ToHashSet(StringComparer.Ordinal);
            foreach (var row in inventoryRows.Where(r => !keepKeys.Contains(r.Key)).ToArray()) inventoryRows.Remove(row);
            int targetIdx = 0;
            foreach (var item in syntheticItems)
            {
                var row = inventoryRows.FirstOrDefault(r => r.Key == item.Key);
                if (row == null) { row = new(item){SlotOrder=targetIdx}; inventoryRows.Insert(targetIdx, row); }
                else
                {
                    int curIdx = inventoryRows.IndexOf(row);
                    if (curIdx != targetIdx) inventoryRows.Move(curIdx, targetIdx);
                }
                UpdateRow(row,targetIdx,[item],!busy && item.CanEditQuantity,ReferenceEquals(row,focusedDirect));
                targetIdx++;
            }
            int pos = 0;
            foreach (string key in recentItems)
            {
                if (inventoryRows.FirstOrDefault(r => r.Key == key) is not { } row) continue;
                int idx = inventoryRows.IndexOf(row);
                if (idx != pos) inventoryRows.Move(idx, pos);
                pos++;
            }
            if (refreshOrder) { orderPending=true; RefreshItemOrder(); }
            ItemsStatus.ToolTip=ItemsConditions.ToolTip=null;
            PanelLanguage.Bind(ItemsStatus,TextBlock.TextProperty,"Quick.Items",inventoryRows.Count);
            PanelLanguage.Bind(ItemsConditions,TextBlock.TextProperty,"Quick.ItemRule");
            PanelLanguage.Bind(EmptyInventory,TextBlock.TextProperty,"Trainer.InventoryWaiting");
            EmptyInventory.Visibility = inventoryRows.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            UpdateInventorySearchChrome();
            return;
        }

        if (directFieldInventory)
        {
            directFieldInventory = false;
            directInventoryPlayerId = "";
            inventoryRows.Clear();
            recentItems.Clear();
        }
        inventoryVerified=held!=null;
        if(held!=null)inventoryConditions=held.EditConditions;
        ItemsConditions.ToolTip=inventoryConditions;
        PanelLanguage.Bind(ItemsConditions, TextBlock.TextProperty,
            held != null || inventoryConditions.Length == 0 ? "Trainer.CurrentItemConditions" : "Trainer.PreviousItemConditions",
            string.IsNullOrWhiteSpace(inventoryConditions) ? new PanelLanguage.Fragment("Trainer.NoItemConditions") :
                PlayerCopy.IsTechnical(inventoryConditions) ? new PanelLanguage.Fragment("Quick.Conditions") : inventoryConditions);
        EmptyInventory.Visibility=inventoryRows.Count==0?Visibility.Visible:Visibility.Collapsed;
        if(held==null)
        {
            ItemsStatus.ToolTip=inventory?.Message;
            foreach(var row in inventoryRows)row.Disable();
            PanelLanguage.Bind(ItemsStatus, TextBlock.TextProperty, "Trainer.WithSuffix",
                inventory?.Message is { Length: >0 } detail && !PlayerCopy.IsTechnical(detail)
                    ? detail : new PanelLanguage.Fragment("Trainer.OldInventory"),
                new PanelLanguage.Fragment(inventoryRows.Count > 0 ? "Trainer.OldInventoryHint" : "Trainer.UnknownQuantity"));
            PanelLanguage.Bind(EmptyInventory, TextBlock.TextProperty, "Trainer.IncompleteInventory");
            UpdateInventorySearchChrome();
            return;
        }
        var groups=ItemQuantityPolicy.DisplayGroups(held);
        var focused=(Keyboard.FocusedElement as System.Windows.Controls.TextBox)?.DataContext as InventoryRow;
        foreach(var row in inventoryRows.Where(r=>!groups.Any(g=>g[0].Key==r.Key)).ToArray())inventoryRows.Remove(row);
        int slot=0;
        foreach(var group in groups)
        {
            var item=group[0];
            var row=inventoryRows.FirstOrDefault(r=>r.Key==item.Key);
            if(row==null){row=new(item){SlotOrder=slot};inventoryRows.Add(row);}
            UpdateRow(row,slot++,group,!busy&&held.CanApply,ReferenceEquals(row,focused));
        }
        int at=0;
        foreach (string key in recentItems)
        {
            if (inventoryRows.FirstOrDefault(r=>r.Key==key) is not {} row)continue;
            int index=inventoryRows.IndexOf(row);
            if (index!=at)inventoryRows.Move(index,at);
            at++;
        }
        if (refreshOrder) { orderPending=true; RefreshItemOrder(); }
        ItemsStatus.ToolTip=held.Message;
        if (PlayerCopy.IsTechnical(held.Message))
            PanelLanguage.Bind(ItemsStatus,TextBlock.TextProperty,"Quick.Items",inventoryRows.Count);
        else PanelLanguage.Bind(ItemsStatus, TextBlock.TextProperty, "Trainer.InventoryGroups", held.Message, inventoryRows.Count);
        EmptyInventory.Visibility=inventoryRows.Count==0?Visibility.Visible:Visibility.Collapsed;
        PanelLanguage.Bind(EmptyInventory, TextBlock.TextProperty, "Trainer.VerifiedEmpty");
        UpdateInventorySearchChrome();
    }
    internal void AcceptItemResult(ItemQuantityRequest request,ItemQuantityResult? result)
    {
        Say(result?.Message??"道具执行结果未知；先核对背包，不自动重试。");
        if(result is {Attempted:true,Verified:true,OutcomeUnknown:false})
        {
            recentItems.Remove(request.ItemKey);
            recentItems.Insert(0,request.ItemKey);
        }
    }
    void ChangeItemQuantity_Click(object sender,RoutedEventArgs e)
    {if((sender as FrameworkElement)?.DataContext is InventoryRow row)SendQuantity(row);}
    internal void NoteInventoryFieldApplied(string fieldKey)
    {
        if (string.IsNullOrWhiteSpace(fieldKey)) return;
        recentItems.Remove(fieldKey);
        recentItems.Insert(0, fieldKey);
    }

    internal void SendQuantity(InventoryRow row)
    {
        if (!itemView || !inventoryVerified || operationBusy || !row.CanApply || !inventoryRows.Contains(row)) return;
        if (row.HasStalePreview){Say("道具实读数量已变化，请输入目标数量后再应用。");return;}
        if(row.QuantityAction() is not {} action)
        {
            Say(directFieldInventory
                ? "目标数量请输入非负整数（按当前游戏堆叠上限与底层类型校验）。"
                : "目标请输入0至9999的整数；多资源道具暂不能跨资源减少，请查看本项说明。");
            return;
        }
        dispatch(action with { OwnerIdentity = directFieldInventory ? directInventoryPlayerId : inventoryIdentity });
    }
    void ItemValue_KeyDown(object sender,KeyEventArgs e)
    {
        if((sender as FrameworkElement)?.DataContext is not InventoryRow row)return;
        if(e.Key==Key.Enter){e.Handled=true;SendQuantity(row);}
        else if(e.Key==Key.Escape){e.Handled=true;row.ResetTarget();Say("已取消未应用的数量输入。");}
    }
}

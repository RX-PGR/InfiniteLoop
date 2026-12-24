using System.Collections.Concurrent;
using System.Globalization;
using AscNet.Common.MsgPack;
using AscNet.Common.Util;
using AscNet.GameServer.Handlers;
using AscNet.Table.V2.share.bigworld.common.task;
using AscNet.Table.V2.share.task;
using MessagePack;
using Newtonsoft.Json.Linq;

namespace AscNet.GameServer.Game;

/// <summary>
/// Region-safe pushes. The builders read the shared EN-derived tables; a TW/KR/JP/CN client resolves every
/// pushed id against its own local tables and logs/stalls on unknown ids. One filter at the push boundary drops
/// ids the client's region lacks; EN and regions without overrides are untouched.
/// </summary>
internal static class ClientRegionTables
{
    private sealed class RegionExclusions
    {
        public static readonly RegionExclusions Empty = new(new());

        private readonly Dictionary<string, HashSet<int>> byCategory;

        public RegionExclusions(Dictionary<string, HashSet<int>> byCategory)
        {
            this.byCategory = byCategory;
        }

        public bool Contains(string category, int id) =>
            byCategory.TryGetValue(category, out HashSet<int>? set) && set.Contains(id);

        public bool Contains(string category, uint id) =>
            id <= int.MaxValue && Contains(category, (int)id);

        public bool Contains(string category, long id) =>
            id is >= int.MinValue and <= int.MaxValue && Contains(category, (int)id);

        public bool ContainsDynamic(string category, object? value)
        {
            if (value is null)
                return false;
            try
            {
                return Contains(category, Convert.ToInt64(value, CultureInfo.InvariantCulture));
            }
            catch
            {
                return false;
            }
        }
    }

    private static readonly ConcurrentDictionary<string, HashSet<int>?> taskIds = new();
    private static readonly ConcurrentDictionary<string, RegionExclusions?> exclusionsByRegion = new();

    /// <summary>Task ids the region's client has, or null when the region reads the shared tables.</summary>
    internal static HashSet<int>? TaskIds(string? region)
    {
        if (string.IsNullOrEmpty(region))
            return null;
        return taskIds.GetOrAdd(region, key =>
        {
            List<TaskTable> own = TableReaderV2.Parse<TaskTable>(key);
            if (ReferenceEquals(own, TableReaderV2.Parse<TaskTable>()))
                return null;
            HashSet<int> ids = own.Select(row => row.Id).ToHashSet();
            ids.UnionWith(TableReaderV2.Parse<BigWorldTaskTable>(key).Select(row => row.Id));
            return ids;
        });
    }

    private static RegionExclusions? Exclusions(string? region)
    {
        if (string.IsNullOrEmpty(region))
            return null;
        return exclusionsByRegion.GetOrAdd(region, static key =>
        {
            string path = JsonSnapshot.ResolvePath(Path.Combine("regions", key, "excluded_ids.json"));
            if (!File.Exists(path))
                return null;
            JObject root = JObject.Parse(File.ReadAllText(path));
            if (root["excluded"] is not JObject excludedObj)
                return RegionExclusions.Empty;
            Dictionary<string, HashSet<int>> map = new(StringComparer.Ordinal);
            foreach (JProperty prop in excludedObj.Properties())
            {
                if (prop.Value is not JArray arr)
                    continue;
                HashSet<int> ids = [];
                foreach (JToken token in arr)
                {
                    if (token.Type == JTokenType.Integer)
                        ids.Add(token.Value<int>());
                }
                if (ids.Count > 0)
                    map[prop.Name] = ids;
            }
            return map.Count == 0 ? RegionExclusions.Empty : new RegionExclusions(map);
        });
    }

    /// <summary>True when a single-item push targets an id the player's client region lacks.</summary>
    internal static bool ShouldSkipPush(string? region, object push)
    {
        if (Exclusions(region) is not { } ex)
            return false;
        return push is NotifyUnlockHideStage hide && ex.Contains("stage", hide.UnlockHideStage);
    }

    /// <summary>Filters a NotifyLogin payload non-destructively for the given client region.</summary>
    internal static void FilterLogin(string? region, NotifyLogin? login)
    {
        if (login is null || Exclusions(region) is not { } ex)
            return;

        if (login.ItemList is { Count: > 0 })
            login.ItemList = login.ItemList.Where(item => !ex.Contains("item", item.Id)).ToList();
        if (login.ItemRecycleDict is { Count: > 0 })
        {
            foreach (int id in login.ItemRecycleDict.Keys.Where(id => ex.Contains("item", id)).ToList())
                login.ItemRecycleDict.Remove(id);
        }
        if (login.EquipList is { Count: > 0 })
            login.EquipList = login.EquipList.Where(equip => !ex.Contains("equip", equip.TemplateId)).ToList();
        if (login.FashionList is { Count: > 0 })
            login.FashionList = login.FashionList.Where(fashion => !ex.Contains("fashion", fashion.Id)).ToList();
        if (login.WeaponFashionList is { Count: > 0 })
            login.WeaponFashionList = login.WeaponFashionList.Where(wf => !ex.Contains("weaponFashion", wf.Id)).ToList();
        if (login.HeadPortraitList is { Count: > 0 })
            login.HeadPortraitList = login.HeadPortraitList.Where(head => !ex.Contains("headPortrait", head.Id)).ToList();
        if (login.FubenData?.StageData is { Count: > 0 })
        {
            foreach (long stageId in login.FubenData.StageData.Keys.Where(id => ex.Contains("stage", id)).ToList())
                login.FubenData.StageData.Remove(stageId);
        }
        if (login.FubenData?.UnlockHideStages is { Count: > 0 })
            login.FubenData.UnlockHideStages = login.FubenData.UnlockHideStages.Where(id => !ex.ContainsDynamic("stage", id)).ToList();
    }

    /// <summary>Drops task ids and any region-missing catalog ids from outgoing typed pushes, non-destructively.</summary>
    internal static void FilterPush(string? region, object push)
    {
        FilterTasks(region, push);
        if (Exclusions(region) is not { } ex)
            return;

        switch (push)
        {
            case NotifyLogin login:
                FilterLogin(region, login);
                break;
            case NotifyScoreTitleData titles:
                if (titles.TitleInfos is { Count: > 0 })
                    titles.TitleInfos = titles.TitleInfos.Where(t => !ex.Contains("scoreTitle", t.Id)).ToList();
                break;
            case NotifyChatLoginData chat:
                if (chat.UnlockEmojis is { Count: > 0 })
                    chat.UnlockEmojis = chat.UnlockEmojis.Where(e => !ex.Contains("emoji", e.Id)).ToList();
                break;
            case NotifyArchiveLoginData archive:
                if (archive.Equips is { Count: > 0 })
                    archive.Equips = archive.Equips.Where(e => !ex.Contains("equip", e.Id)).ToList();
                if (archive.AwarenessUnlockIds is { Count: > 0 })
                    archive.AwarenessUnlockIds = archive.AwarenessUnlockIds.Where(id => !ex.Contains("equipSuit", id)).ToList();
                if (archive.AwarenessSettings is { Count: > 0 })
                    archive.AwarenessSettings = archive.AwarenessSettings.Where(id => !ex.Contains("awarenessSetting", id)).ToList();
                if (archive.UnlockCgs is { Count: > 0 })
                    archive.UnlockCgs = archive.UnlockCgs.Where(id => !ex.Contains("cgDetail", id)).ToList();
                if (archive.UnlockMails is { Count: > 0 })
                    archive.UnlockMails = archive.UnlockMails.Where(id => !ex.Contains("archiveMail", id)).ToList();
                if (archive.UnlockStoryDetails is { Count: > 0 })
                    archive.UnlockStoryDetails = archive.UnlockStoryDetails.Where(id => !ex.ContainsDynamic("storyDetail", id)).ToList();
                break;
            case NotifyArchiveCgs cgs:
                if (cgs.UnlockCgs is { Count: > 0 })
                    cgs.UnlockCgs = cgs.UnlockCgs.Where(id => !ex.Contains("cgDetail", id)).ToList();
                break;
            case NotifyDormitoryData dorm:
                if (dorm.FurnitureUnlockList is { Count: > 0 })
                    dorm.FurnitureUnlockList = dorm.FurnitureUnlockList.Where(id => !ex.Contains("furniture", id)).ToList();
                if (dorm.FurnitureList is { Count: > 0 })
                    dorm.FurnitureList = dorm.FurnitureList.Where(f => !ex.Contains("furniture", f.ConfigId)).ToList();
                break;
            case NotifyItemDataList items:
                if (items.ItemDataList is { Count: > 0 })
                    items.ItemDataList = items.ItemDataList.Where(i => !ex.Contains("item", i.Id)).ToList();
                if (items.ItemRecycleDict is { Count: > 0 })
                {
                    foreach (int id in items.ItemRecycleDict.Keys.Where(id => ex.Contains("item", id)).ToList())
                        items.ItemRecycleDict.Remove(id);
                }
                break;
            case NotifyEquipDataList equips:
                if (equips.EquipDataList is { Count: > 0 })
                    equips.EquipDataList = equips.EquipDataList.Where(e => !ex.Contains("equip", e.TemplateId)).ToList();
                break;
            case FashionSyncNotify fashions:
                if (fashions.FashionList is { Count: > 0 })
                    fashions.FashionList = fashions.FashionList.Where(f => !ex.Contains("fashion", f.Id)).ToList();
                break;
            case NotifyWeaponFashionInfo wf:
                if (wf.WeaponFashionDataList is { Count: > 0 })
                    wf.WeaponFashionDataList = wf.WeaponFashionDataList.Where(w => !ex.Contains("weaponFashion", w.Id)).ToList();
                break;
            case NotifyHeadPortraitInfos heads:
                if (heads.Heads is { Count: > 0 })
                    heads.Heads = heads.Heads.Where(h => !ex.Contains("headPortrait", h.Id)).ToList();
                break;
            case NotifyStageData stages:
                if (stages.StageList is { Count: > 0 })
                    stages.StageList = stages.StageList.Where(s => !ex.Contains("stage", s.StageId)).ToList();
                break;
        }
    }

    /// <summary>Drops task ids the player's client region lacks from a task push, in place.</summary>
    internal static void FilterTasks(string? region, object push)
    {
        if (TaskIds(region) is not { } ids)
            return;
        switch (push)
        {
            case NotifyTask { Tasks: { } sync }:
                sync.Tasks.RemoveAll(task => !ids.Contains((int)task.Id));
                break;
            case NotifyTaskData { TaskData: { } login }:
                login.Tasks.RemoveAll(task => !ids.Contains((int)task.Id));
                login.FinishedTasks.RemoveAll(id => !ids.Contains(id));
                break;
        }
    }

    /// <summary>Serialized-push form of <see cref="FilterTasks"/> (theatre mutations queue NotifyTask as bytes).</summary>
    internal static byte[] FilterTasks(string? region, string name, byte[] push)
    {
        if (name != nameof(NotifyTask) || TaskIds(region) is null)
            return push;
        NotifyTask notify = MessagePackSerializer.Deserialize<NotifyTask>(push);
        int before = notify.Tasks?.Tasks.Count ?? 0;
        FilterTasks(region, notify);
        return notify.Tasks is not null && notify.Tasks.Tasks.Count != before ? MessagePackSerializer.Serialize(notify) : push;
    }
}

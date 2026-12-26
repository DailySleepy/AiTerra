using System;
using System.Collections.Generic;
using System.Text.Json;
using Terraria;
using Terraria.ID;
using Terraria.ModLoader;

namespace AiTerra
{
    public static class InventoryDrop
    {
        static string _last = "{\"outcome\":\"idle\",\"running\":false}";
        // 12-07 修 12-06 克 K2:带上排队的和最近排队丢完的
        public static string StatusJson()
        {
            string last = System.Threading.Volatile.Read(ref _last);
            string extra;
            lock (_q) extra = QueueJson();
            return extra.Length == 0 || !last.EndsWith("}") ? last : last.Substring(0, last.Length - 1) + extra + "}";
        }

        // ───── 【/drop 排队】(12-07 修 12-06 克 K2)─────
        // 克连着发几个 /drop(间隔几帧),只有最后一个真丢出去了,要隔 1.5 秒一个一个发。日志 1206_203801:398453 土块、398469 木箭、398472 照明弹
        // 三个都记了"丢出",地上看到了土块和照明弹,木箭没再出现 —— 推测是联机客户端丢东西都借 Main.item[400] 这一格发 21 号包,
        // 几帧内连丢,服务器那边没跟上(没查实是哪一步丢的)。现在:离上一次丢不到 GapTicks,或者前面还有排队的,就排队,
        // 由 InventoryDropSystem 每 GapTicks 丢一个;回包说排在第几、大概几秒后丢。/drop {"items":[...]} 一次排好几样
        public const int GapTicks = 60;
        sealed class Queued
        {
            public string Item; public int Slot = -1, Type, Seq; public int? Count;
            public bool AllowFav, AllowBuild, AllowCore, NearShimmer, ByName;
        }
        static readonly List<Queued> _q = new();
        static readonly List<string> _qDone = new();   // 最近排队丢完的(最多 12 条),/drop_status 的 queue_done
        static uint _lastDropTick;
        static bool _everDropped;
        static int _seq;

        static string QueueJson()
        {
            if (_q.Count == 0 && _qDone.Count == 0) return "";
            var sb = new System.Text.StringBuilder(",\"queue\":[");
            for (int i = 0; i < _q.Count; i++)
            {
                if (i > 0) sb.Append(',');
                sb.Append("{\"pos\":").Append(i + 1).Append(",\"id\":").Append(_q[i].Seq).Append(",\"item\":\"")
                  .Append(HttpServerSystem.JsonEscPublic(_q[i].Type > 0 ? Lang.GetItemNameValue(_q[i].Type) : _q[i].Item ?? "")).Append("\"}");
            }
            sb.Append("],\"queue_done\":[").Append(string.Join(",", _qDone)).Append(']');
            return sb.ToString();
        }

        // 现在能不能直接丢(前面没排队的、离上一次丢够 GapTicks)
        static bool CanDropNow() => _q.Count == 0 && (!_everDropped || Main.GameUpdateCount - _lastDropTick >= GapTicks);

        // HTTP 入口:按名字(byName)或按格号丢。能马上丢就马上丢(回包和以前一样),不能就排队
        public static (int Status, string Body) DropOrQueue(string item, int slot, int? count, bool allowFav, bool allowBuild, bool nearShimmer, bool byName, bool allowCore = false)
        {
            var p = Main.LocalPlayer;
            if (Main.gameMenu || p == null || !p.active || p.dead) return Fail("no_player", slot);
            // 先查一遍:背包里没有、收藏了、建材没给 allow_building、核心常驻物没给 allow_core,当场报,不排队
            int s = byName ? FindSlot(p, item, allowFav) : slot;
            if (byName && s < 0) return Fail(MissingWhy(p, item, allowFav), -1, extra: item);
            if (!byName && (s < 0 || s >= 58)) return Fail("slot_out_of_range", slot);
            var src = p.inventory[s];
            if (src == null || src.IsAir) return Fail("empty_slot", s);
            if (src.favorited && !allowFav) return Fail("favorited", s);
            if (IsBuildingStaple(src.type) && !allowBuild) return Fail("building_material", s, extra: src.Name);
            if (!allowCore && CoreDropReason(p, s, src, count) is { } coreWhy) return Fail("core_item", s, extra: $"{src.Name}({coreWhy})");
            if (CanDropNow())
            {
                AllowNearShimmer = nearShimmer;
                return byName && count.HasValue ? DropByName(item, count, allowFav, allowBuild, allowCore) : Drop(s, count, allowFav, allowBuild, allowCore);
            }
            var q = Enqueue(p, byName ? item : null, s, count, allowFav, allowBuild, allowCore, nearShimmer, byName);
            return (200, QueuedBody(q));
        }

        static Queued Enqueue(Player p, string item, int slot, int? count, bool allowFav, bool allowBuild, bool allowCore, bool nearShimmer, bool byName)
        {
            var q = new Queued { Item = item, Slot = slot, Type = p.inventory[slot]?.type ?? 0, Count = count, AllowFav = allowFav, AllowBuild = allowBuild, AllowCore = allowCore, NearShimmer = nearShimmer, ByName = byName, Seq = ++_seq };
            lock (_q) _q.Add(q);
            DiagLog.Write($"[drop] 排队 #{q.Seq} {Lang.GetItemNameValue(q.Type)}{(count.HasValue ? "x" + count : "")} 第 {_q.Count} 个");
            return q;
        }

        static string QueuedBody(Queued q)
        {
            int pos = _q.IndexOf(q) + 1;
            uint since = _everDropped ? Main.GameUpdateCount - _lastDropTick : GapTicks;
            double eta = (System.Math.Max(0, GapTicks - (int)System.Math.Min(since, GapTicks)) + (pos - 1) * GapTicks) / 60.0;
            return JsonSerializer.Serialize(new { ok = true, accepted = true, queued = true, outcome = "queued", running = true, id = q.Seq, position = pos,
                item = Lang.GetItemNameValue(q.Type), item_id = q.Type, count = q.Count, eta_seconds = System.Math.Round(eta, 1),
                note = $"连着丢的东西排队,每 {GapTicks / 60.0:0.#} 秒丢一个(联机连丢太快会丢失),这件排第 {pos} 个;结果看 /drop_status 的 queue_done" }, Day2Http.JsonOpt);
        }

        // /drop {"slots":[12,13,14]}:按格号批量排队丢弃(自动去重，严格按原格号丢弃不波及他格)
        public static (int Status, string Body) DropManySlots(List<int> slots, bool allowFav, bool allowBuild, bool nearShimmer, bool allowCore = false)
        {
            var p = Main.LocalPlayer;
            if (Main.gameMenu || p == null || !p.active || p.dead) return Fail("no_player", -1);
            var accepted = new List<object>();
            var rejected = new List<object>();
            var seen = new HashSet<int>();
            foreach (int s in slots)
            {
                if (!seen.Add(s)) continue;
                string coreWhy = null;
                string why = s < 0 || s >= 58 ? "slot_out_of_range"
                    : (p.inventory[s] == null || p.inventory[s].IsAir) ? "empty_slot"
                    : p.inventory[s].favorited && !allowFav ? "favorited"
                    : IsBuildingStaple(p.inventory[s].type) && !allowBuild ? "building_material"
                    : !allowCore && (coreWhy = CoreDropReason(p, s, p.inventory[s], null)) != null ? "core_item" : null;
                if (why != null) { rejected.Add(new { slot = s, error = why, detail = coreWhy != null ? $"{p.inventory[s].Name}({coreWhy}) — {Explain(why)}" : Explain(why) }); continue; }
                var q = Enqueue(p, null, s, null, allowFav, allowBuild, allowCore, nearShimmer, false);
                accepted.Add(new { slot = s, item = Lang.GetItemNameValue(q.Type), id = q.Seq, position = _q.IndexOf(q) + 1 });
            }
            if (accepted.Count > 0 && _q.Count > 0 && (!_everDropped || Main.GameUpdateCount - _lastDropTick >= GapTicks)) RunNext();
            string body = JsonSerializer.Serialize(new { ok = accepted.Count > 0, accepted = accepted.Count > 0, queued = accepted, rejected,
                note = $"按格号每 {GapTicks / 60.0:0.#} 秒丢一格,结果看 /drop_status 的 queue_done"
                    + (rejected.Count > 0 ? ";rejected 里的没排上(土石加 allow_building:true、收藏加 allow_favorited:true、核心常驻物加 allow_core:true)" : "") }, Day2Http.JsonOpt);
            return (accepted.Count > 0 ? 200 : 409, body);
        }

        // /drop {"items":[...]}:一次排好几样。每样先查一遍,查不过的写进 rejected,查过的排队(第一样能马上丢就马上丢)
        public static (int Status, string Body) DropMany(List<(string item, int? count)> items, bool allowFav, bool allowBuild, bool nearShimmer, bool allowCore = false)
        {
            var p = Main.LocalPlayer;
            if (Main.gameMenu || p == null || !p.active || p.dead) return Fail("no_player", -1);
            var accepted = new List<object>();
            var rejected = new List<object>();
            foreach (var (item, count) in items)
            {
                int s = FindSlot(p, item, allowFav);
                string coreWhy = null;
                string why = s < 0 ? MissingWhy(p, item, allowFav)
                    : IsBuildingStaple(p.inventory[s].type) && !allowBuild ? "building_material"
                    : count is <= 0 ? "invalid_count"
                    : !allowCore && (coreWhy = CoreDropReason(p, s, p.inventory[s], count)) != null ? "core_item" : null;
                if (why != null) { rejected.Add(new { item, error = why, detail = coreWhy != null ? $"{p.inventory[s].Name}({coreWhy}) — {Explain(why)}" : Explain(why) }); continue; }
                var q = Enqueue(p, item, s, count, allowFav, allowBuild, allowCore, nearShimmer, true);
                accepted.Add(new { item = Lang.GetItemNameValue(q.Type), id = q.Seq, position = _q.IndexOf(q) + 1 });
            }
            // 能马上丢就把第一个当场丢掉(Tick 下一帧也会丢,这里只是不白等)
            if (accepted.Count > 0 && _q.Count > 0 && (!_everDropped || Main.GameUpdateCount - _lastDropTick >= GapTicks)) RunNext();
            string body = JsonSerializer.Serialize(new { ok = accepted.Count > 0, accepted = accepted.Count > 0, queued = accepted, rejected,
                note = $"按顺序每 {GapTicks / 60.0:0.#} 秒丢一个,大约 {System.Math.Round(accepted.Count * GapTicks / 60.0, 1)} 秒丢完;结果看 /drop_status 的 queue_done"
                    + (rejected.Count > 0 ? ";rejected 里的没排上(建材加 allow_building:true、收藏加 allow_favorited:true、核心常驻物加 allow_core:true)" : "") }, Day2Http.JsonOpt);
            return (accepted.Count > 0 ? 200 : 409, body);
        }

        // 丢排在最前面的那个,结果记进 queue_done
        static void RunNext()
        {
            Queued q;
            lock (_q) { if (_q.Count == 0) return; q = _q[0]; _q.RemoveAt(0); }
            var p = Main.LocalPlayer;
            (int Status, string Body) r;
            if (p == null || !p.active || p.dead) r = Fail("no_player", q.Slot);
            else
            {
                AllowNearShimmer = q.NearShimmer;
                // 按格号丢(!q.ByName)严禁 fallback 到别格同种物品，按名字丢才重找
                int s = q.Slot >= 0 && q.Slot < 58 && p.inventory[q.Slot] is { IsAir: false } it && it.type == q.Type
                    ? q.Slot
                    : (q.ByName ? FindSlot(p, q.Type.ToString(), q.AllowFav) : -1);
                r = s < 0 ? Fail("item_not_in_inventory", q.Slot, extra: Lang.GetItemNameValue(q.Type))
                    : q.ByName && q.Count.HasValue ? DropByName(q.Type.ToString(), q.Count, q.AllowFav, q.AllowBuild, q.AllowCore)
                    : Drop(s, q.Count, q.AllowFav, q.AllowBuild, q.AllowCore);
                AllowNearShimmer = false;
            }
            bool ok = r.Status == 200;
            string why = "";
            try { using var d = JsonDocument.Parse(r.Body); if (d.RootElement.TryGetProperty("reason", out var rv) && rv.ValueKind == JsonValueKind.String) why = rv.GetString(); } catch { }
            lock (_q)
            {
                _qDone.Add("{\"id\":" + q.Seq + ",\"item\":\"" + HttpServerSystem.JsonEscPublic(Lang.GetItemNameValue(q.Type)) + "\",\"ok\":" + (ok ? "true" : "false")
                    + (why.Length > 0 ? ",\"reason\":\"" + HttpServerSystem.JsonEscPublic(why) + "\"" : "") + "}");
                while (_qDone.Count > 12) _qDone.RemoveAt(0);
            }
            if (!ok) DiagLog.Write($"[drop] 排队 #{q.Seq} {Lang.GetItemNameValue(q.Type)} 没丢成:{why}");
        }

        internal static void TickQueue()
        {
            if (_q.Count == 0) return;
            if (_everDropped && Main.GameUpdateCount - _lastDropTick < GapTicks) return;
            RunNext();
        }

        internal static void ForgetQueue() { lock (_q) { _q.Clear(); _qDone.Clear(); } _everDropped = false; }
        // 土和石头是建筑材料(垫方块、搭桥、填土吃水),默认不让丢,要丢得明说 allowBuilding(11-05:之前 8000 土丢没了)
        public static bool IsBuildingStaple(int type) => type is ItemID.DirtBlock or ItemID.StoneBlock;

        // 核心常驻物品保护(魔镜/虚空袋/钱币槽/药水袋/最好工具/正在骑乘或杂项栏未装备的最后 1 件坐骑或钩爪),默认不丢,要丢加 allow_core:true
        public static string CoreDropReason(Player p, int slot, Item it, int? requestedCount)
        {
            if (p == null || it == null || it.IsAir) return null;
            if (SellJob.CoreProtectedReason(p, slot, it, checkSelected: false) is { } core) return core;
            int dropAmt = requestedCount.HasValue ? Math.Min(requestedCount.Value, it.stack) : it.stack;
            int total = 0, limit = Math.Min(50, p.inventory.Length);
            for (int i = 0; i < limit; i++)
                if (p.inventory[i] is { IsAir: false } x && x.type == it.type) total += x.stack;
            if (total - dropAmt <= 0 && SellJob.AutoKeepLastReason(p, it) is { } lastWhy) return lastWhy;
            return null;
        }

        // 【联机丢东西报 drop_not_observed,而且东西其实丢出去了】(11-19 联机第五天 克 bug 13:/drop {"item":"珍珠沙块","count":768}
        // 连续几样都回 409 drop_not_observed)。IL 核对原版:
        //   - Item.NewItem_Inner 在联机客户端【不挑世界物品槽】,固定用 Main.item[400](Main.maxItems 那一格,数组长 401),
        //     槽位由服务器收到 21 号包后再分配、广播回来;
        //   - Player.DropSelectedItem 把这件放进 Main.item[num](num=400)后【自己就发了 SendData(21, number: 400)】。
        // 以前只在 0~399 里找这件,联机永远找不到 → 报 drop_not_observed 并且【没扣背包】—— 可服务器已经收到 21 号包把东西放到地上了,
        // 等于凭空复制一份(地上一份、背包里还在;克那天 /pet_bank 存进去 珍珠沙块x2304 = 3×768,很可能就是这么来的)。
        // 现在:联机认 400 这一格(本机临时的那件),认到就扣背包、发 SyncEquipment;世界里真正的那件等服务器回包才有,
        // 回包到了(一般几帧)再给它本机的 noGrabDelay 补上,别马上被自己捡回来(服务器那边原版另给了 ownIgnore=自己、ownTime=100)
        public static (int Status, string Body) Drop(int slot, int? requestedCount, bool allowFavorited, bool allowBuilding = false, bool allowCore = false)
        {
            var p = Main.LocalPlayer;
            var r = DropOne(p, slot, requestedCount, allowFavorited, allowBuilding, allowCore);
            if (r.Why != null) return Fail(r.Why, slot, extra: r.Extra);
            bool mp = Main.netMode == NetmodeID.MultiplayerClient;
            var source = p.inventory[slot];
            string body = JsonSerializer.Serialize(new { ok = true, accepted = true, outcome = "done", running = false,
                slot, item_id = r.Type, item = Lang.GetItemNameValue(r.Type), dropped = r.Count, remaining = source == null || source.IsAir ? 0 : source.stack,
                world_item_id = r.WorldIndex, pickup_delay_ticks = mp ? 100 : 600, no_autopick_seconds = RecentTicks / 60,
                note = mp ? "联机:地上那件由服务器分配槽位,world_item_id=-1;原版服务器给丢的人 100 帧捡不起来,本机等回包后再补 600 帧" : null }, Day2Http.JsonOpt);
            System.Threading.Volatile.Write(ref _last, body);
            return (200, body);
        }

        // 【按名字丢要丢够数】(11-19 克 bug 13 顺带):一种东西分在好几格时,以前只丢找到的第一格(最多一格的量)。
        // 现在一格一格丢,丢够 count(不给 count = 全丢)为止
        public static (int Status, string Body) DropByName(string item, int? requestedCount, bool allowFavorited, bool allowBuilding = false, bool allowCore = false)
        {
            var p = Main.LocalPlayer;
            if (Main.gameMenu || p == null || !p.active || p.dead) return Fail("no_player", -1);
            int first = FindSlot(p, item, allowFavorited);
            if (first < 0) return Fail(MissingWhy(p, item, allowFavorited), -1, extra: item);
            int type = p.inventory[first].type;
            int want = requestedCount ?? int.MaxValue, done = 0, worldIndex = -1, guard = 0;
            var slots = new List<int>();
            string lastWhy = null, lastExtra = null;
            while (done < want && guard++ < 58)
            {
                int s = FindSlot(p, type.ToString(), allowFavorited);
                if (s < 0) break;
                var r = DropOne(p, s, Math.Min(want - done, p.inventory[s].stack), allowFavorited, allowBuilding, allowCore);
                if (r.Why != null) { lastWhy = r.Why; lastExtra = r.Extra; break; }
                done += r.Count; slots.Add(s);
                if (worldIndex < 0) worldIndex = r.WorldIndex;
                // 12-07 K2:联机一帧只丢一格,剩下的排队隔 GapTicks 再丢(同一帧连丢几格和连发 /drop 是同一个风险)
                if (Main.netMode == NetmodeID.MultiplayerClient && done < want) break;
            }
            if (done <= 0) return Fail(lastWhy ?? "drop_failed", first, extra: lastExtra);
            bool mp = Main.netMode == NetmodeID.MultiplayerClient;
            Queued rest = null;
            if (mp && done < want && lastWhy == null && FindSlot(p, type.ToString(), allowFavorited) is int rs && rs >= 0)
                rest = Enqueue(p, type.ToString(), rs, requestedCount.HasValue ? want - done : null, allowFavorited, allowBuilding, allowCore, AllowNearShimmer, true);
            int left = 0;
            for (int i = 0; i < 58; i++) if (p.inventory[i] is { } it && !it.IsAir && it.type == type) left += it.stack;
            string body = JsonSerializer.Serialize(new { ok = true, accepted = true, outcome = rest != null ? "partial_queued" : done < want && requestedCount.HasValue ? "partial" : "done", running = rest != null,
                rest_queued = rest == null ? null : new { id = rest.Seq, position = _q.IndexOf(rest) + 1, note = "联机一次只丢一格,剩下的排队每秒丢一格,看 /drop_status 的 queue_done" },
                slot = first, slots, item_id = type, item = Lang.GetItemNameValue(type), dropped = done, requested = requestedCount, remaining = left,
                world_item_id = worldIndex, pickup_delay_ticks = mp ? 100 : 600, no_autopick_seconds = RecentTicks / 60, stopped_because = lastWhy,
                note = mp ? "联机:地上那件由服务器分配槽位,world_item_id=-1;原版服务器给丢的人 100 帧捡不起来,本机等回包后再补 600 帧" : null }, Day2Http.JsonOpt);
            System.Threading.Volatile.Write(ref _last, body);
            return (200, body);
        }

        // /drop 带 near_shimmer:true 时 HTTP 那边临时打开
        public static bool AllowNearShimmer;

        struct DropResult { public string Why, Extra; public int Count, Type, WorldIndex; }

        static DropResult DropOne(Player p, int slot, int? requestedCount, bool allowFavorited, bool allowBuilding, bool allowCore)
        {
            if (Main.gameMenu || p == null || !p.active || p.dead) return new DropResult { Why = "no_player" };
            if (slot < 0 || slot >= 58) return new DropResult { Why = "slot_out_of_range" };
            var source = p.inventory[slot];
            if (source == null || source.IsAir) return new DropResult { Why = "empty_slot" };
            if (requestedCount is <= 0) return new DropResult { Why = "invalid_count" };
            if (source.favorited && !allowFavorited) return new DropResult { Why = "favorited", Extra = source.Name };
            if (IsBuildingStaple(source.type) && !allowBuilding) return new DropResult { Why = "building_material", Extra = source.Name };
            if (!allowCore && CoreDropReason(p, slot, source, requestedCount) is { } coreWhy) return new DropResult { Why = "core_item", Extra = $"{source.Name}({coreWhy})" };
            // 11-26 P0-2:鼠标上卡着东西先清掉(放回背包/扔脚下),不再直接报 cursor_occupied
            if (CursorItem.Holding) CursorItem.Clear(p, "/drop 之前");
            // 11-26 P0-3:鱼在微光湖边给 Nek 扔「护佑 烈火手套」,漂进微光被拆了。微光 5 格内、这件能被微光转换的,不丢(加 near_shimmer:true 才丢)
            if (!AllowNearShimmer && ShimmerItems.NearShimmer(p, 5, 5) && source.CanShimmer()) return new DropResult { Why = "near_shimmer" };
            if (!Main.mouseItem.IsAir) return new DropResult { Why = "cursor_occupied" };
            bool mp = Main.netMode == NetmodeID.MultiplayerClient;
            // 单人要有空的世界物品槽;联机本机固定用 400 号临时格,槽位满不满是服务器的事
            if (!mp)
            {
                bool free = false;
                for (int i = 0; i < Main.maxItems; i++) if (Main.item[i] == null || !Main.item[i].active) { free = true; break; }
                if (!free) return new DropResult { Why = "world_items_full" };
            }
            int before = source.stack, count = Math.Min(requestedCount ?? before, before), type = source.type;
            HashSet<int> seen = mp ? ActiveOfType(type) : null;
            Item dropped = source.Clone(); dropped.stack = count; dropped.favorited = false;
            Item spawned = dropped;
            p.DropSelectedItem(slot, ref dropped);
            int worldIndex = -1;
            // 联机多看一格:Main.item[400](Main.item 长度是 maxItems+1)
            int last = mp ? Math.Min(Main.maxItems, Main.item.Length - 1) : Main.maxItems - 1;
            for (int i = 0; i <= last; i++)
                if (ReferenceEquals(Main.item[i], spawned) && spawned.active) { worldIndex = i; break; }
            if (worldIndex < 0) return new DropResult { Why = "drop_not_observed" };
            if (mp)
            {
                // 400 是本机临时格,不是世界里的槽位号;真正的那件等服务器广播回来
                worldIndex = -1;
                _mpPending.Add(new Pending { Type = type, Count = count, Before = seen, Until = Main.GameUpdateCount + (uint)MpWatchTicks });
            }
            else spawned.noGrabDelay = 600;
            source.stack -= count;
            if (source.stack <= 0) source.TurnToAir();
            if (mp) NetMessage.SendData(MessageID.SyncEquipment, number: p.whoAmI, number2: slot);
            Recipe.FindRecipes();
            NoteDropped(p, type);
            _lastDropTick = Main.GameUpdateCount; _everDropped = true;   // 12-07 K2:排队按这个隔开
            DiagLog.Write($"[drop] 丢出 {Lang.GetItemNameValue(type)}x{count} (槽{slot}){(mp ? " 联机,等服务器回包" : $" 世界物品#{worldIndex}")}");
            return new DropResult { Count = count, Type = type, WorldIndex = worldIndex };
        }

        // ---- 【刚 /drop 丢掉的别又自动捡回来】(11-20 联机第六天 bug 18:为了腾格子捡女猎人圆盾扔了泥块、腐肉,
        // noGrabDelay(单人 10 秒、联机服务器 100 帧)一过,人还站在旁边,原版路过就吸回来了,只好回家存箱)。
        // 记下丢的种类和地点:RecentTicks 内、离丢的地方 RecentCells 格内的同种东西,自动拾取(LootTag.CanPickup→LootPickup.Blocks)不捡。
        // agent 点名 /loot_go 去捡、交易收东西照常放行(Blocks 里先判那两条)
        sealed class Dropped { public int Type, X, Y; public uint Until; }
        static readonly List<Dropped> _recent = new();
        public const int RecentTicks = 60 * 120, RecentCells = 25;

        static void NoteDropped(Player p, int type)
        {
            _recent.RemoveAll(d => Main.GameUpdateCount >= d.Until);
            _recent.Add(new Dropped { Type = type, X = (int)(p.Center.X / 16f), Y = (int)(p.Center.Y / 16f), Until = Main.GameUpdateCount + RecentTicks });
        }

        // 这件地上的东西是不是刚自己 /drop 丢的(同种、离丢的地方近、还在 2 分钟内)
        public static bool RecentlyDropped(Item item)
        {
            if (_recent.Count == 0 || item == null || item.IsAir) return false;
            uint now = Main.GameUpdateCount;
            int x = (int)(item.Center.X / 16f), y = (int)(item.Center.Y / 16f);
            foreach (var d in _recent)
                if (d.Type == item.type && now < d.Until && Math.Abs(d.X - x) <= RecentCells && Math.Abs(d.Y - y) <= RecentCells) return true;
            return false;
        }

        public static void ForgetDropped() => _recent.Clear();

        // ---- 联机:等服务器把丢出去的那件广播回来,给它补本机的 noGrabDelay ----
        sealed class Pending { public int Type, Count; public HashSet<int> Before; public uint Until; }
        static readonly List<Pending> _mpPending = new();
        const int MpWatchTicks = 120;

        static HashSet<int> ActiveOfType(int type)
        {
            var s = new HashSet<int>();
            for (int i = 0; i < Main.maxItems; i++) if (Main.item[i] is { active: true } it && it.type == type) s.Add(i);
            return s;
        }

        internal static void TickMp()
        {
            if (_mpPending.Count == 0) return;
            var p = Main.LocalPlayer;
            for (int k = _mpPending.Count - 1; k >= 0; k--)
            {
                var w = _mpPending[k];
                if (p == null || Main.GameUpdateCount > w.Until) { _mpPending.RemoveAt(k); continue; }
                for (int i = 0; i < Main.maxItems; i++)
                {
                    var it = Main.item[i];
                    if (it == null || !it.active || it.type != w.Type || w.Before.Contains(i)) continue;
                    if (Math.Abs(it.Center.X - p.Center.X) > 30 * 16 || Math.Abs(it.Center.Y - p.Center.Y) > 30 * 16) continue;
                    it.noGrabDelay = 600;
                    w.Before.Add(i);
                    _mpPending.RemoveAt(k);
                    break;
                }
            }
        }

        // 按物品找背包格:id、内部名(MagmaStone)、显示名(岩浆石)都认。
        // 优先从主背包后排(49→10)再到钱币弹药(57→50)最后热键栏(9→0,手持格放最后),避免清多余掉落时先动热键栏;收藏的除非明说可以丢
        // 11-19 克 bug 12:名字统一走 HttpServerSystem.ResolveItemName(内部名、当前语言显示名、合成表、模组物品都认),和 /loot_go、/shimmer 一个口径
        public static int FindSlot(Player p, string item, bool allowFavorited)
        {
            if (p == null || string.IsNullOrWhiteSpace(item)) return -1;
            item = item.Trim();
            int type = int.TryParse(item, out int id) ? id : ItemID.Search.TryGetId(item, out id) ? id : Math.Max(0, HttpServerSystem.ResolveItemNamePublic(item));
            bool MatchAt(int i)
            {
                var it = p.inventory[i];
                if (it == null || it.IsAir || it.favorited && !allowFavorited) return false;
                return type > 0 ? it.type == type : string.Equals(it.Name, item, StringComparison.OrdinalIgnoreCase);
            }
            for (int i = 49; i >= 10; i--) if (MatchAt(i)) return i;
            for (int i = 57; i >= 50; i--) if (MatchAt(i)) return i;
            for (int i = 9; i >= 0; i--) if (i != p.selectedItem && MatchAt(i)) return i;
            if (p.selectedItem is >= 0 and < 10 && MatchAt(p.selectedItem)) return p.selectedItem;
            return -1;
        }

        // 12-02 通用 C:找不到这件时分清「真没有」和「有但收藏了」(以前收藏的也报 item_not_in_inventory,像是背包里没有)
        public static string MissingWhy(Player p, string item, bool allowFavorited) =>
            !allowFavorited && p != null && FindSlot(p, item, true) >= 0 ? "favorited" : "item_not_in_inventory";

        // 12-02 通用 C:每个短码一句人话(插件和 PowerShell 拿到 409 时只看得到 error/reason/detail)
        public static string Explain(string reason) => reason switch
        {
            "no_player" => "人不在世界里(在菜单/死了/没进图),等复活或进世界再丢",
            "slot_out_of_range" => "slot 是背包真实格号 0~57(0~49 背包、50~53 钱币、54~57 弹药),不是 /state 列表的下标;推荐直接给 item(名字或 id)",
            "empty_slot" => "那一格是空的;背包会因为捡东西挪位,推荐直接给 item(名字或 id)",
            "invalid_count" => "count 要 ≥1;不给 count 就丢整格(按名字丢 = 全丢)",
            "favorited" => "这件被收藏(锁)了,默认不丢;确定要丢加 \"allow_favorited\":true",
            "building_material" => "土块和石块是建筑材料(垫方块、搭桥、填水),默认不丢;确定要丢加 \"allow_building\":true",
            "core_item" => "这是核心常驻物品(魔镜/手机/海螺、虚空袋、钱币槽、药水袋/旗帜盒、最好镐/斧/锤/钓竿、正在骑乘或未装备的唯一坐骑/钩爪),默认不丢;确定要丢加 \"allow_core\":true",
            "near_shimmer" => "离微光不到 5 格,丢下去会漂进微光被转换(拆成材料或变成别的)。走远几格再丢;真要在这儿丢加 near_shimmer:true",
            "cursor_occupied" => "鼠标上卡着东西放不回背包;先 /drop {\"cursor\":true} 清鼠标再丢",
            "world_items_full" => "世界里地上的掉落物满了(400 件),先捡一些或等它们消失再丢",
            "drop_not_observed" => "按了丢但没看到东西落地,背包没扣;过一两秒重试,联机可能是服务器没回包",
            "item_not_in_inventory" => "背包(含弹药/钱币格)里没有这件;名字要和游戏里一致,也可以给物品 id。药水袋/虚空袋里的要先 /ig_bags withdraw 取出来",
            "drop_failed" => "一件都没丢出去,原因不明;看 /drop_status 或日志 [drop]",
            _ => null,
        };

        static (int Status, string Body) Fail(string reason, int slot, int status = 409, string extra = null)
        {
            // 12-07 K2:建材/核心物被拦时 hint 直接写怎么改(插件/PowerShell 409 常常只显示 error 和 hint)
            string hint = reason == "building_material"
                ? $"土块/石块默认受保护;确定要丢请重发加上 \"allow_building\":true(批量丢用 {{\"items\":[\"{extra ?? "土块"}\"],\"allow_building\":true}})"
                : reason == "core_item"
                ? $"核心常驻物品默认受保护({extra ?? "核心物"});确定要丢请重发加上 \"allow_core\":true"
                : reason == "favorited" ? "收藏的要加 \"allow_favorited\":true" : null;
            string body = JsonSerializer.Serialize(new { ok = false, accepted = false, outcome = "failed", running = false, error = reason, reason, slot,
                item = extra, detail = Explain(reason), hint, help = "GET /help?op=drop" }, Day2Http.JsonOpt);
            System.Threading.Volatile.Write(ref _last, body);
            return (status, body);
        }
    }

    // 联机丢东西后等服务器回包(InventoryDrop.TickMp)
    public class InventoryDropSystem : ModSystem
    {
        public override void OnWorldUnload() { InventoryDrop.ForgetDropped(); InventoryDrop.ForgetQueue(); }

        public override void PostUpdateEverything()
        {
            if (Main.dedServ || Main.gameMenu) return;
            InventoryDrop.TickQueue();   // 12-07 K2:排队的 /drop 单人也要丢
            if (Main.netMode != NetmodeID.MultiplayerClient) return;
            InventoryDrop.TickMp();
        }
    }
}

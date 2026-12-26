using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using Terraria;
using Terraria.ID;

namespace AiTerra
{
	// 【MagicStorage 高层业务操作与查询助手】
	// 给 Stash / HomeStash / StashLedger / ChestFinder / CraftCoordinator / Situation 提供统一的只读感知与目标选择。
	public static class MagicStorageOps
	{
		public sealed class StoreTarget
		{
			public int HeartX, HeartY;
			public int AccessX, AccessY;
			public int Dist;
			public int FreeSlots;
			public bool IsRemote;
			public string PortableName = "";
			public string HeartName = "";
		}

		public sealed class TakeHit
		{
			public int HeartX, HeartY;
			public int AccessX, AccessY;
			public int Dist;
			public int Count;
			public bool IsRemote;
			public string PortableName = "";
		}

		// 在主线程快速获取当前快照(单机实时扫,联机用最新缓存或本机已加载区块)
		public static MagicStorageCompat.WorldSnapshot CurrentSnapshot()
		{
			if (!MagicStorageCompat.Loaded) return null;
			if (Main.netMode != NetmodeID.MultiplayerClient)
				return MagicStorageCompat.ScanWorld(Main.LocalPlayer, includeItems: true);
			return MagicStorageNet.CachedSnapshot ?? MagicStorageCompat.ScanWorld(Main.LocalPlayer, includeItems: true);
		}

		public static bool CanInteractTile2x2(Player p, int tx, int ty)
		{
			if (p == null) return false;
			return Reach.CanInteract(p, tx, ty)
				|| Reach.CanInteract(p, tx + 1, ty)
				|| Reach.CanInteract(p, tx, ty + 1)
				|| Reach.CanInteract(p, tx + 1, ty + 1);
		}

		public static int ChebDist(Player p, int x, int y)
		{
			if (p == null) return 0;
			int cx = (int)(p.Center.X / 16f), cy = (int)(p.Center.Y / 16f);
			return Math.Max(Math.Abs(x - cx), Math.Abs(y - cy));
		}

		public static (int x, int y, int dist) NearestAccess(Player p, MagicStorageCompat.HeartInfo h)
		{
			int bx = h.X, by = h.Y, bd = ChebDist(p, h.X, h.Y);
			if (h.Accesses != null)
			{
				foreach (var a in h.Accesses)
				{
					if (a == null || a.Length < 2) continue;
					int d = ChebDist(p, a[0], a[1]);
					if (d < bd) { bd = d; bx = a[0]; by = a[1]; }
				}
			}
			return (bx, by, bd);
		}

		// 所有可访问核心里某物品总数(供 StashLedger.CountInChests / GearAdvice / /have / KeyWhere)
		public static int CountStored(int type, MagicStorageCompat.WorldSnapshot snap = null)
		{
			if (!MagicStorageCompat.Loaded || type <= 0) return 0;
			snap ??= CurrentSnapshot();
			if (snap?.Hearts == null) return 0;
			int sum = 0;
			foreach (var h in snap.Hearts)
				foreach (var it in h.Items)
					if (it.Type == type) sum += it.Stack;
			return sum;
		}

		// 查找某样物品在魔法存储中的位置(不限距离,用于 KeyWhere / Find)
		public static (int heartX, int heartY, int dist, int count)? FindAnywhere(Player p, int type, MagicStorageCompat.WorldSnapshot snap = null)
		{
			if (!MagicStorageCompat.Loaded || type <= 0) return null;
			snap ??= CurrentSnapshot();
			if (snap?.Hearts == null) return null;
			(int hx, int hy, int dist, int cnt)? best = null;
			foreach (var h in snap.Hearts)
			{
				int cnt = h.Items.Where(i => i.Type == type).Sum(i => i.Stack);
				if (cnt <= 0) continue;
				var (_, _, d) = NearestAccess(p, h);
				if (best == null || d < best.Value.dist) best = (h.X, h.Y, d, cnt);
			}
			return best;
		}

		// 家锚点:返回带真实容量的魔法存储核心中容量最大(并列取最近)的一个
		public static (int x, int y, int cap, int used)? BestHomeHeart(Player p, MagicStorageCompat.WorldSnapshot snap = null)
		{
			if (!MagicStorageCompat.Loaded) return null;
			snap ??= CurrentSnapshot();
			if (snap?.Hearts == null || snap.Hearts.Count == 0) return null;
			var valid = snap.Hearts.Where(h => h.Capacity > 0 || h.CraftAccesses.Count > 0).ToList();
			if (valid.Count == 0) return null;
			var pick = valid.OrderByDescending(h => h.Capacity).ThenBy(h => ChebDist(p, h.X, h.Y)).First();
			return (pick.X, pick.Y, pick.Capacity, pick.Used);
		}

		// 估计给定半径/家范围内魔法存储的剩余可存格数(给 HomeStash.PlanWithdraw 用)
		public static int FreeSlotsForHome(Player p, int radius, MagicStorageCompat.WorldSnapshot snap = null)
		{
			if (!MagicStorageCompat.Loaded || p == null) return 0;
			snap ??= CurrentSnapshot();
			if (snap?.Hearts == null || snap.Hearts.Count == 0) return 0;

			// 若有可用便携存取核心,直接返回其对应核心的空位
			var port = MagicStorageCompat.BestPortableStorage(p);
			if (port != null)
			{
				var ph = ResolveHeartForPortable(snap, port);
				if (ph != null) return ph.Free;
			}

			int maxR = Math.Max(radius, 400);
			int free = 0;
			foreach (var h in snap.Hearts)
			{
				var (_, _, d) = NearestAccess(p, h);
				if (d <= maxR) free += h.Free;
			}
			return free;
		}

		// 把便携核心绑定的坐标(可能是核心自身,也可能是制作单元坐标)解析为快照中的 HeartInfo
		public static MagicStorageCompat.HeartInfo ResolveHeartForPortable(MagicStorageCompat.WorldSnapshot snap, MagicStorageCompat.PortableInfo port)
		{
			if (snap?.Hearts == null || port == null || !port.Bound) return null;
			var direct = snap.Hearts.FirstOrDefault(h => h.X == port.TargetX && h.Y == port.TargetY);
			if (direct != null) return direct;
			return snap.Hearts.FirstOrDefault(h =>
				h.Accesses.Any(a => a[0] == port.TargetX && a[1] == port.TargetY)
				|| h.CraftAccesses.Any(c => c.X == port.TargetX && c.Y == port.TargetY));
		}

		// 选择存入目标:
		//   1) 背包有可达的 PortableAccess 且绑定核心有空位(或可叠堆) -> 远程直存;
		//   2) 否则在 radius(或放大到 400 的家里)内找最近的可用核心入口。
		public static StoreTarget BestStoreTarget(Player p, int radius, bool reachOnly, IEnumerable<int> itemTypesToStore, MagicStorageCompat.WorldSnapshot snap = null)
		{
			if (!MagicStorageCompat.Loaded || p == null) return null;
			snap ??= CurrentSnapshot();
			if (snap?.Hearts == null || snap.Hearts.Count == 0) return null;

			var wantTypes = itemTypesToStore != null ? new HashSet<int>(itemTypesToStore) : null;
			bool CanAccept(MagicStorageCompat.HeartInfo h)
			{
				if (h.Capacity <= 0) return false;
				if (h.Free > 0) return true;
				// 核心已满格时,若待存物品里有核心已有且可堆叠的同种物品,仍可存入叠加
				if (wantTypes != null && wantTypes.Count > 0)
					return h.Items.Any(it => wantTypes.Contains(it.Type));
				return false;
			}

			// 1. 便携核心优先(不走路直接远程存)
			if (!reachOnly)
			{
				var port = MagicStorageCompat.BestPortableStorage(p);
				if (port != null)
				{
					var ph = ResolveHeartForPortable(snap, port);
					if (ph != null && CanAccept(ph))
					{
						return new StoreTarget
						{
							HeartX = ph.X, HeartY = ph.Y,
							AccessX = port.TargetX, AccessY = port.TargetY,
							Dist = 0, FreeSlots = ph.Free,
							IsRemote = true, PortableName = port.ItemName, HeartName = ph.Name,
						};
					}
				}
			}

			// 2. 半径内(非 reachOnly 时可放大到 400 格内家里的核心)
			int limit = reachOnly ? 16 : Math.Max(radius, 400);
			StoreTarget best = null;
			foreach (var h in snap.Hearts)
			{
				if (!CanAccept(h)) continue;
				var (ax, ay, d) = NearestAccess(p, h);
				if (reachOnly && !CanInteractTile2x2(p, ax, ay)) continue;
				if (d > limit) continue;
				if (best == null || d < best.Dist)
				{
					best = new StoreTarget
					{
						HeartX = h.X, HeartY = h.Y,
						AccessX = ax, AccessY = ay,
						Dist = d, FreeSlots = h.Free,
						IsRemote = false, HeartName = h.Name,
					};
				}
			}
			return best;
		}

		// 查找取物目标(按指定 itemType)。先看便携核心可达,再看 radius 内(或任意远处提示)
		public static TakeHit FindTakeTarget(Player p, int itemType, int radius, MagicStorageCompat.WorldSnapshot snap, out (int x, int y, int dist, int count)? farHit)
		{
			farHit = null;
			if (!MagicStorageCompat.Loaded || p == null || itemType <= 0) return null;
			snap ??= CurrentSnapshot();
			if (snap?.Hearts == null || snap.Hearts.Count == 0) return null;

			// 1. 便携核心可达且有货
			var port = MagicStorageCompat.BestPortableStorage(p);
			if (port != null)
			{
				var ph = ResolveHeartForPortable(snap, port);
				if (ph != null)
				{
					int cnt = ph.Items.Where(i => i.Type == itemType).Sum(i => i.Stack);
					if (cnt > 0)
					{
						return new TakeHit
						{
							HeartX = ph.X, HeartY = ph.Y,
							AccessX = port.TargetX, AccessY = port.TargetY,
							Dist = 0, Count = cnt,
							IsRemote = true, PortableName = port.ItemName,
						};
					}
				}
			}

			// 2. 扫描各核心:半径内的取最近;超出半径的记进 farHit 方便提示加大 radius
			TakeHit best = null;
			foreach (var h in snap.Hearts)
			{
				int cnt = h.Items.Where(i => i.Type == itemType).Sum(i => i.Stack);
				if (cnt <= 0) continue;
				var (ax, ay, d) = NearestAccess(p, h);
				if (d <= radius)
				{
					if (best == null || d < best.Dist)
						best = new TakeHit { HeartX = h.X, HeartY = h.Y, AccessX = ax, AccessY = ay, Dist = d, Count = cnt };
				}
				else if (farHit == null || d < farHit.Value.dist)
				{
					farHit = (ax, ay, d, cnt);
				}
			}
			return best;
		}

		// 找最近的制作单元(可指定坐标优先;若持有可达便携制作访问器也一并返回)
		public static (MagicStorageCompat.HeartInfo heart, MagicStorageCompat.CraftingAccessInfo ca, int dist, MagicStorageCompat.PortableInfo portable)?
			FindCraftingAccess(Player p, MagicStorageCompat.WorldSnapshot snap = null, int? wantX = null, int? wantY = null)
		{
			if (!MagicStorageCompat.Loaded || p == null) return null;
			snap ??= CurrentSnapshot();
			if (snap?.Hearts == null || snap.Hearts.Count == 0) return null;

			var port = MagicStorageCompat.BestPortableCrafting(p, wantX, wantY);
			if (port != null)
			{
				foreach (var h in snap.Hearts)
				{
					var ca = h.CraftAccesses.FirstOrDefault(c => c.X == port.TargetX && c.Y == port.TargetY);
					if (ca != null && (wantX == null || (ca.X == wantX && ca.Y == wantY)))
						return (h, ca, 0, port);
				}
			}

			(MagicStorageCompat.HeartInfo heart, MagicStorageCompat.CraftingAccessInfo ca, int dist, MagicStorageCompat.PortableInfo portable)? best = null;
			foreach (var h in snap.Hearts)
			{
				foreach (var ca in h.CraftAccesses)
				{
					if (wantX is int wx && wantY is int wy && (ca.X != wx || ca.Y != wy)) continue;
					int d = ChebDist(p, ca.X, ca.Y);
					if (best == null || d < best.Value.dist) best = (h, ca, d, null);
				}
			}
			return best;
		}

		// 检查任意制作单元中是否已经放过某工作台(tileType),给 CraftRefusalJson 防重复合成用
		public static (int x, int y, int dist, string name)? FindStationInCraftingAccess(Player p, int wantTile, MagicStorageCompat.WorldSnapshot snap = null)
		{
			if (!MagicStorageCompat.Loaded || p == null || wantTile < 0) return null;
			snap ??= CurrentSnapshot();
			if (snap?.Hearts == null) return null;
			(int x, int y, int dist, string name)? best = null;
			foreach (var h in snap.Hearts)
			{
				foreach (var ca in h.CraftAccesses)
				{
					if (!MagicStorageCompat.StationsHaveTile(p, ca.Stations, wantTile)) continue;
					int d = ChebDist(p, ca.X, ca.Y);
					if (best == null || d < best.Value.dist) best = (ca.X, ca.Y, d, "魔法制作单元");
				}
			}
			return best;
		}

		// ──────── JSON 序列化(供 /stash_list, /stash_chests, /ms_status, /situation) ────────

		static string Q(string s) => "\"" + HttpServerSystem.JsonEscPublic(s ?? "") + "\"";

		static string ItemsObj(Dictionary<string, int> d) =>
			"{" + string.Join(",", d.Select(kv => Q(kv.Key) + ":" + kv.Value)) + "}";

		// 供 /stash_list 与 /stash_chests 合并展示魔法存储内容,同时把数量累加进 totalOut
		public static string StashListArrayJson(
			Player p,
			MagicStorageCompat.WorldSnapshot snap,
			string filterName,
			int? maxRadius,
			Dictionary<string, int> totalOut)
		{
			if (snap == null || !snap.Loaded || snap.Hearts.Count == 0) return "[]";
			bool filter = !string.IsNullOrWhiteSpace(filterName);
			string q = (filterName ?? "").Trim();
			var port = p != null ? MagicStorageCompat.BestPortableStorage(p) : null;
			var parts = new List<string>();
			foreach (var h in snap.Hearts)
			{
				var (ax, ay, dist) = NearestAccess(p, h);
				bool viaPort = port != null && ResolveHeartForPortable(snap, port) == h;
				if (maxRadius is int r && dist > r && !viaPort) continue;

				var items = new Dictionary<string, int>();
				foreach (var e in h.Items)
				{
					if (filter && !Stash.MatchesType(e.Type, q)) continue;
					string nm = Lang.GetItemNameValue(e.Type);
					if (string.IsNullOrEmpty(nm)) continue;
					items[nm] = items.GetValueOrDefault(nm) + e.Stack;
					if (totalOut != null) totalOut[nm] = totalOut.GetValueOrDefault(nm) + e.Stack;
				}
				if (filter && items.Count == 0) continue;

				var caList = h.CraftAccesses.Select(c => $"[{c.X},{c.Y}]");
				parts.Add("{"
					+ $"\"x\":{h.X},\"y\":{h.Y}"
					+ $",\"access\":[{ax},{ay}]"
					+ $",\"dist\":{(viaPort ? 0 : dist)}"
					+ $",\"remote\":{(viaPort ? "true" : "false")}"
					+ $",\"used\":{h.Used},\"capacity\":{h.Capacity},\"free\":{h.Free}"
					+ (h.HasCreative ? ",\"has_creative\":true" : "")
					+ $",\"crafting_accesses\":[{string.Join(",", caList)}]"
					+ $",\"items\":{ItemsObj(items)}"
					+ "}");
			}
			return "[" + string.Join(",", parts) + "]";
		}

		// 供 POST /ms_status 返回完整状态
		public static string StatusJson(Player p, MagicStorageCompat.WorldSnapshot snap)
		{
			if (!MagicStorageCompat.Loaded)
				return "{\"ok\":true,\"loaded\":false,\"hearts\":[],\"portables\":[]}";

			snap ??= new MagicStorageCompat.WorldSnapshot { Loaded = true, Live = false };
			var heartParts = new List<string>();
			foreach (var h in snap.Hearts)
			{
				var (ax, ay, dist) = NearestAccess(p, h);
				var accJson = string.Join(",", h.Accesses.Select(a => $"[{a[0]},{a[1]}]"));
				var caParts = new List<string>();
				foreach (var c in h.CraftAccesses)
				{
					var stJson = string.Join(",", c.Stations.Select(t => $"{{\"id\":{t},\"name\":{Q(Lang.GetItemNameValue(t))}}}"));
					caParts.Add($"{{\"x\":{c.X},\"y\":{c.Y},\"dist\":{ChebDist(p, c.X, c.Y)},\"count\":{c.Stations.Count},\"max\":{MagicStorageCompat.MaxStations},\"stations\":[{stJson}]}}");
				}
				heartParts.Add("{"
					+ $"\"x\":{h.X},\"y\":{h.Y}"
					+ (string.IsNullOrEmpty(h.Name) ? "" : $",\"name\":{Q(h.Name)}")
					+ $",\"nearest_access\":[{ax},{ay}],\"dist\":{dist}"
					+ $",\"used\":{h.Used},\"capacity\":{h.Capacity},\"free\":{h.Free}"
					+ $",\"item_kinds\":{h.Items.Select(i => i.Type).Distinct().Count()}"
					+ (h.HasCreative ? ",\"has_creative\":true" : "")
					+ $",\"accesses\":[{accJson}]"
					+ $",\"crafting_accesses\":[{string.Join(",", caParts)}]"
					+ "}");
			}

			var portParts = new List<string>();
			if (p != null)
			{
				foreach (var pt in MagicStorageCompat.FindPortables(p))
				{
					portParts.Add("{"
						+ $"\"kind\":{Q(pt.IsCrafting ? "crafting" : "storage")}"
						+ $",\"name\":{Q(pt.ItemName)},\"id\":{pt.ItemType}"
						+ $",\"slot\":{pt.Slot},\"in_void_bag\":{(pt.InVoidBag ? "true" : "false")}"
						+ $",\"bound\":{(pt.Bound ? "true" : "false")}"
						+ (pt.Bound ? $",\"target\":[{pt.TargetX},{pt.TargetY}]" : "")
						+ $",\"in_range\":{(pt.InRange ? "true" : "false")}"
						+ $",\"unlimited\":{(pt.Unlimited ? "true" : "false")}"
						+ "}");
				}
			}

			return "{"
				+ "\"ok\":true,\"loaded\":true"
				+ $",\"live\":{(snap.Live ? "true" : "false")}"
				+ (snap.Truncated ? ",\"truncated\":true" : "")
				+ $",\"hearts\":[{string.Join(",", heartParts)}]"
				+ $",\"portables\":[{string.Join(",", portParts)}]"
				+ "}";
		}

		// 供 /situation 附带一行简洁摘要(未装或世界无核心返回 null)
		public static string SituationBrief(Player p)
		{
			if (!MagicStorageCompat.Loaded || p == null) return null;
			var snap = CurrentSnapshot();
			if (snap?.Hearts == null || snap.Hearts.Count == 0) return null;
			var h = snap.Hearts.OrderByDescending(x => x.Capacity).ThenBy(x => ChebDist(p, x.X, x.Y)).First();
			var (ax, ay, dist) = NearestAccess(p, h);
			var portS = MagicStorageCompat.BestPortableStorage(p);
			var portC = MagicStorageCompat.BestPortableCrafting(p);
			var sb = new StringBuilder();
			sb.Append($"魔法存储核心 ({h.X},{h.Y}) 容 {h.Used}/{h.Capacity}(空 {h.Free}),最近接口 ({ax},{ay}) 距 {dist} 格");
			if (h.CraftAccesses.Count > 0)
			{
				var c = h.CraftAccesses.OrderBy(x => ChebDist(p, x.X, x.Y)).First();
				sb.Append($";制作单元 ({c.X},{c.Y}) 已放 {c.Stations.Count}/{MagicStorageCompat.MaxStations} 个工作台(增删用 /ms_station, 站在旁边可直接 /craft 用仓库材料合成)");
			}
			if (portS != null) sb.Append($";背包有便携存取({portS.ItemName},当前可达)");
			if (portC != null) sb.Append($";背包有便携制作({portC.ItemName},当前可达)");
			return sb.ToString();
		}
	}
}

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using Terraria;
using Terraria.ID;
using Terraria.ModLoader;
using Terraria.ModLoader.IO;

namespace AiTerra
{
	// 【MagicStorage 多人联机权威协议 (Pk = 217)】
	// 解决 MagicStorage 客户端三大联机问题:
	//   1) 玩家在野外时家里区块未加载,客户端 TileEntity.ByPosition 看不到远端核心 → 由服务端权威扫描回传;
	//   2) 客户端未开 UI 时直接走 MagicStorage 官方 TryWithdraw/TryDeposit 会触发 ReciveServerStorageResult NRE → 服务端原子执行并由 MagicStorage 广播 TileEntitySharing;
	//   3) 官方 SendCraftRequest 强制产物进核心、SendDepositStation 退回覆盖 Main.mouseItem → 服务端原子执行后按需 ItemIO 回发客户端入背包并 SyncEquipment。
	public static class MagicStorageNet
	{
		public const byte Pk = 217;
		const string Log = "[ms-net]";

		const byte OpSnapshotReq = 1, OpSnapshotRep = 2;
		const byte OpDepositReq = 3, OpDepositRep = 4;
		const byte OpWithdrawReq = 5, OpWithdrawRep = 6;
		const byte OpCraftReq = 7, OpCraftRep = 8;
		const byte OpStationDepReq = 9, OpStationDepRep = 10;
		const byte OpStationWdrReq = 11, OpStationWdrRep = 12;

		static readonly JsonSerializerOptions JsonOpt = new() { PropertyNameCaseInsensitive = true };
		static int _seq;

		// 回包信箱(支持 HTTP 线程同步等待 + 游戏主线程非阻塞轮询)
		static readonly ConcurrentDictionary<int, object> _replies = new();

		// 客户端最新一次权威快照缓存(供主线程无阻塞读取:StashLedger.CountInChests / HomeStash.HomeTile / GearAdvice / Situation)
		static volatile MagicStorageCompat.WorldSnapshot _cached;
		static long _cachedAtMs;
		static int _bgRefreshSeq;

		public static MagicStorageCompat.WorldSnapshot CachedSnapshot => _cached;

		// 清空缓存(切换世界时)
		public static void ClearCache()
		{
			_cached = null;
			_cachedAtMs = 0;
			_replies.Clear();
			_bgRefreshSeq = 0;
		}

		// 在主线程低频异步触发一次快照刷新(不阻塞主线程),确保 HomeTile / CountInChests / Situation 随时有近期数据
		public static void MaybeRefreshCacheAsync(int minAgeMs = 8000)
		{
			if (!MagicStorageCompat.Loaded) return;
			if (Main.netMode != NetmodeID.MultiplayerClient)
			{
				long now = Environment.TickCount64;
				if (_cached == null || now - _cachedAtMs >= minAgeMs)
				{
					_cached = MagicStorageCompat.ScanWorld(Main.LocalPlayer, includeItems: true);
					_cachedAtMs = now;
				}
				return;
			}
			// 检查上次后台刷新是否已有回包
			if (_bgRefreshSeq != 0 && _replies.TryRemove(_bgRefreshSeq, out object got))
			{
				_bgRefreshSeq = 0;
				if (got is MagicStorageCompat.WorldSnapshot s) { _cached = s; _cachedAtMs = Environment.TickCount64; }
			}
			long t = Environment.TickCount64;
			if (_bgRefreshSeq == 0 && (_cached == null || t - _cachedAtMs >= minAgeMs))
				_bgRefreshSeq = SendSnapshotAsync(includeItems: true);
		}

		// ──────── 回包数据结构 ────────

		public sealed class DepositReply
		{
			public bool Ok;
			public string Error = "";
			public List<(int type, int stack, string name)> Moved = new();
			public List<(int slot, Item leftover)> Leftovers = new();
		}

		public sealed class WithdrawReply
		{
			public bool Ok;
			public string Error = "";
			public List<Item> Items = new();
		}

		public sealed class CraftReply
		{
			public bool Ok;
			public string Error = "";
			public int Crafted;
			public int Overflow;
			public string Stop = "";
			public List<Item> ToPlayer = new();
			public List<(string Name, int Count, int Prefix)> Made = new();
			public Dictionary<int, int> UsedFromBag = new();
		}

		public sealed class StationReply
		{
			public bool Ok;
			public string Error = "";
			public Item Withdrawn;
		}

		// ──────── 公开查询接口(HTTP 线程同步 / 主线程非阻塞) ────────

		// HTTP 线程调用:单机走 OnMain 直读;联机发包问服务端(超时降级读本机已加载区块)
		public static MagicStorageCompat.WorldSnapshot QuerySnapshotSync(bool includeItems = true, int timeoutMs = 4000)
		{
			if (!MagicStorageCompat.Loaded) return new MagicStorageCompat.WorldSnapshot { Loaded = false, Live = true };
			if (Main.netMode != NetmodeID.MultiplayerClient)
			{
				MagicStorageCompat.WorldSnapshot snap = null;
				if (MainThread.IsCurrent) snap = MagicStorageCompat.ScanWorld(Main.LocalPlayer, includeItems);
				else HttpServerSystem.OnMain(() => snap = MagicStorageCompat.ScanWorld(Main.LocalPlayer, includeItems), out _, 2500);
				if (snap != null && includeItems) { _cached = snap; _cachedAtMs = Environment.TickCount64; }
				return snap ?? new MagicStorageCompat.WorldSnapshot { Loaded = true, Live = false };
			}
			if (MainThread.IsCurrent)
			{
				// 主线程不可阻塞等包:优先返回缓存,否则读本地已加载区块
				return _cached ?? MagicStorageCompat.ScanWorld(Main.LocalPlayer, includeItems);
			}
			int seq = 0;
			if (!HttpServerSystem.OnMain(() => { seq = SendSnapshotAsync(includeItems); return true; }, out _, 2500))
				return _cached ?? new MagicStorageCompat.WorldSnapshot { Loaded = true, Live = false };
			if (WaitReply<MagicStorageCompat.WorldSnapshot>(seq, timeoutMs) is { } liveSnap)
			{
				if (includeItems) { _cached = liveSnap; _cachedAtMs = Environment.TickCount64; }
				return liveSnap;
			}
			DiagLog.Write($"{Log} 联机查询魔法存储快照超时,降级读本地");
			MagicStorageCompat.WorldSnapshot fb = null;
			HttpServerSystem.OnMain(() => fb = MagicStorageCompat.ScanWorld(Main.LocalPlayer, includeItems), out _, 2500);
			return fb ?? _cached ?? new MagicStorageCompat.WorldSnapshot { Loaded = true, Live = false };
		}

		// ──────── 客户端异步发包 & 轮询接口(主线程用) ────────

		public static int SendSnapshotAsync(bool includeItems = true)
		{
			int seq = System.Threading.Interlocked.Increment(ref _seq);
			var pk = ModContent.GetInstance<AiTerra>().GetPacket();
			pk.Write(Pk); pk.Write(OpSnapshotReq); pk.Write(seq); pk.Write(includeItems);
			pk.Send();
			return seq;
		}

		// 客户端发送一批(背包槽位, 物品克隆)请求存入指定核心
		public static int SendDepositAsync(int heartX, int heartY, List<(int slot, Item item)> items)
		{
			int seq = System.Threading.Interlocked.Increment(ref _seq);
			var pk = ModContent.GetInstance<AiTerra>().GetPacket();
			pk.Write(Pk); pk.Write(OpDepositReq); pk.Write(seq);
			pk.Write((short)heartX); pk.Write((short)heartY);
			pk.Write((ushort)items.Count);
			foreach (var (slot, it) in items)
			{
				pk.Write((short)slot);
				ItemIO.Send(it, pk, writeStack: true, writeFavorite: true);
			}
			pk.Send();
			return seq;
		}

		public static int SendWithdrawAsync(int heartX, int heartY, int type, int count, int prefix = -1)
		{
			int seq = System.Threading.Interlocked.Increment(ref _seq);
			var pk = ModContent.GetInstance<AiTerra>().GetPacket();
			pk.Write(Pk); pk.Write(OpWithdrawReq); pk.Write(seq);
			pk.Write((short)heartX); pk.Write((short)heartY);
			pk.Write(type); pk.Write(count); pk.Write((short)prefix);
			pk.Send();
			return seq;
		}

		public static int SendCraftAsync(int heartX, int heartY, int recipeIndex, int amount, bool toStorage, Dictionary<int, int> bagCounts)
		{
			int seq = System.Threading.Interlocked.Increment(ref _seq);
			var pk = ModContent.GetInstance<AiTerra>().GetPacket();
			pk.Write(Pk); pk.Write(OpCraftReq); pk.Write(seq);
			pk.Write((short)heartX); pk.Write((short)heartY);
			pk.Write(recipeIndex); pk.Write(amount); pk.Write(toStorage);
			int n = bagCounts?.Count ?? 0;
			pk.Write((ushort)n);
			if (bagCounts != null)
				foreach (var kv in bagCounts) { pk.Write(kv.Key); pk.Write(kv.Value); }
			pk.Send();
			return seq;
		}

		public static int SendStationDepositAsync(int caX, int caY, Item stationItem)
		{
			int seq = System.Threading.Interlocked.Increment(ref _seq);
			var pk = ModContent.GetInstance<AiTerra>().GetPacket();
			pk.Write(Pk); pk.Write(OpStationDepReq); pk.Write(seq);
			pk.Write((short)caX); pk.Write((short)caY);
			ItemIO.Send(stationItem, pk, writeStack: true, writeFavorite: false);
			pk.Send();
			return seq;
		}

		public static int SendStationWithdrawAsync(int caX, int caY, int itemType)
		{
			int seq = System.Threading.Interlocked.Increment(ref _seq);
			var pk = ModContent.GetInstance<AiTerra>().GetPacket();
			pk.Write(Pk); pk.Write(OpStationWdrReq); pk.Write(seq);
			pk.Write((short)caX); pk.Write((short)caY);
			pk.Write(itemType);
			pk.Send();
			return seq;
		}

		public static bool TryTakeReply<T>(int seq, out T reply) where T : class
		{
			reply = null;
			if (seq == 0 || !_replies.TryRemove(seq, out object obj)) return false;
			reply = obj as T;
			return reply != null;
		}

		public static T WaitReply<T>(int seq, int timeoutMs = 4000) where T : class
		{
			var sw = System.Diagnostics.Stopwatch.StartNew();
			while (sw.ElapsedMilliseconds < timeoutMs)
			{
				if (TryTakeReply<T>(seq, out var r)) return r;
				System.Threading.Thread.Sleep(15);
			}
			return null;
		}

		// ──────── 包分发处理(客户端 & 服务端) ────────

		public static void Receive(BinaryReader reader, int whoAmI)
		{
			byte op = reader.ReadByte();
			int seq = reader.ReadInt32();
			try
			{
				switch (op)
				{
					case OpSnapshotReq: HandleSnapshotReq(reader, whoAmI, seq); break;
					case OpSnapshotRep: HandleSnapshotRep(reader, seq); break;
					case OpDepositReq: HandleDepositReq(reader, whoAmI, seq); break;
					case OpDepositRep: HandleDepositRep(reader, seq); break;
					case OpWithdrawReq: HandleWithdrawReq(reader, whoAmI, seq); break;
					case OpWithdrawRep: HandleWithdrawRep(reader, seq); break;
					case OpCraftReq: HandleCraftReq(reader, whoAmI, seq); break;
					case OpCraftRep: HandleCraftRep(reader, seq); break;
					case OpStationDepReq: HandleStationDepReq(reader, whoAmI, seq); break;
					case OpStationDepRep: HandleStationDepRep(reader, seq); break;
					case OpStationWdrReq: HandleStationWdrReq(reader, whoAmI, seq); break;
					case OpStationWdrRep: HandleStationWdrRep(reader, seq); break;
				}
			}
			catch (Exception e)
			{
				DiagLog.Write($"{Log} 处理包 op={op} seq={seq} 异常: {e.Message}");
			}
		}

		// ── 1. 快照 ──

		static void HandleSnapshotReq(BinaryReader r, int whoAmI, int seq)
		{
			bool includeItems = r.ReadBoolean();
			if (Main.netMode != NetmodeID.Server) return;
			var p = whoAmI >= 0 && whoAmI < Main.maxPlayers ? Main.player[whoAmI] : null;
			var snap = MagicStorageCompat.ScanWorld(p, includeItems);
			snap.Live = true;
			string json = SerializeSnapshot(snap);
			var pk = ModContent.GetInstance<AiTerra>().GetPacket();
			pk.Write(Pk); pk.Write(OpSnapshotRep); pk.Write(seq);
			pk.Write(json);
			pk.Send(toClient: whoAmI);
		}

		static string SerializeSnapshot(MagicStorageCompat.WorldSnapshot snap)
		{
			string s = JsonSerializer.Serialize(snap, JsonOpt);
			if (Encoding.UTF8.GetByteCount(s) <= 58000) return s;
			snap.Truncated = true;
			// 超 60KB 包上限时保留每个核心的坐标/容量/工作台和前排高频物品
			foreach (var h in snap.Hearts)
			{
				if (h.Items.Count > 250) h.Items = h.Items.Take(250).ToList();
			}
			s = JsonSerializer.Serialize(snap, JsonOpt);
			if (Encoding.UTF8.GetByteCount(s) <= 58000) return s;
			foreach (var h in snap.Hearts)
			{
				if (h.Items.Count > 80) h.Items = h.Items.Take(80).ToList();
			}
			return JsonSerializer.Serialize(snap, JsonOpt);
		}

		static void HandleSnapshotRep(BinaryReader r, int seq)
		{
			string json = r.ReadString();
			try
			{
				var snap = JsonSerializer.Deserialize<MagicStorageCompat.WorldSnapshot>(json, JsonOpt);
				if (snap != null)
				{
					_replies[seq] = snap;
					if (snap.Hearts.Any(h => h.Items.Count > 0) || _cached == null)
					{
						_cached = snap;
						_cachedAtMs = Environment.TickCount64;
					}
				}
			}
			catch (Exception e) { DiagLog.Write($"{Log} 解码快照失败: {e.Message}"); }
		}

		// ── 2. 存入 ──

		static void HandleDepositReq(BinaryReader r, int whoAmI, int seq)
		{
			int hx = r.ReadInt16(), hy = r.ReadInt16();
			int count = r.ReadUInt16();
			var slots = new List<(int slot, Item item)>(count);
			for (int i = 0; i < count; i++)
			{
				int slot = r.ReadInt16();
				var it = ItemIO.Receive(r, readStack: true, readFavorite: true);
				slots.Add((slot, it));
			}
			if (Main.netMode != NetmodeID.Server) return;

			var p = whoAmI >= 0 && whoAmI < Main.maxPlayers ? Main.player[whoAmI] : null;
			var pk = ModContent.GetInstance<AiTerra>().GetPacket();
			pk.Write(Pk); pk.Write(OpDepositRep); pk.Write(seq);

			if (!MagicStorageCompat.TryGetHeart(hx, hy, out var heart))
			{
				pk.Write(false); pk.Write("heart_not_found");
				pk.Send(toClient: whoAmI);
				return;
			}
			if (p != null && !MagicStorageCompat.CanAccess(heart, p))
			{
				pk.Write(false); pk.Write("access_denied");
				pk.Send(toClient: whoAmI);
				return;
			}

			var moved = MagicStorageCompat.DepositItemsAuthority(heart, p, slots.Select(x => x.item).ToList());
			pk.Write(true); pk.Write("");
			pk.Write((ushort)moved.Count);
			foreach (var m in moved) { pk.Write(m.type); pk.Write(m.stack); pk.Write(m.name ?? ""); }
			var leftovers = slots.Where(x => x.item != null && !x.item.IsAir && x.item.stack > 0).ToList();
			pk.Write((ushort)leftovers.Count);
			foreach (var l in leftovers)
			{
				pk.Write((short)l.slot);
				ItemIO.Send(l.item, pk, writeStack: true, writeFavorite: true);
			}
			pk.Send(toClient: whoAmI);
		}

		static void HandleDepositRep(BinaryReader r, int seq)
		{
			var rep = new DepositReply { Ok = r.ReadBoolean(), Error = r.ReadString() };
			if (rep.Ok)
			{
				int mc = r.ReadUInt16();
				for (int i = 0; i < mc; i++) rep.Moved.Add((r.ReadInt32(), r.ReadInt32(), r.ReadString()));
				int lc = r.ReadUInt16();
				for (int i = 0; i < lc; i++)
				{
					int slot = r.ReadInt16();
					var it = ItemIO.Receive(r, readStack: true, readFavorite: true);
					rep.Leftovers.Add((slot, it));
				}
			}
			_replies[seq] = rep;
		}

		// ── 3. 取出 ──

		static void HandleWithdrawReq(BinaryReader r, int whoAmI, int seq)
		{
			int hx = r.ReadInt16(), hy = r.ReadInt16();
			int type = r.ReadInt32(), count = r.ReadInt32(), prefix = r.ReadInt16();
			if (Main.netMode != NetmodeID.Server) return;

			var p = whoAmI >= 0 && whoAmI < Main.maxPlayers ? Main.player[whoAmI] : null;
			var pk = ModContent.GetInstance<AiTerra>().GetPacket();
			pk.Write(Pk); pk.Write(OpWithdrawRep); pk.Write(seq);

			if (!MagicStorageCompat.TryGetHeart(hx, hy, out var heart))
			{
				pk.Write(false); pk.Write("heart_not_found");
				pk.Send(toClient: whoAmI);
				return;
			}
			if (p != null && !MagicStorageCompat.CanAccess(heart, p))
			{
				pk.Write(false); pk.Write("access_denied");
				pk.Send(toClient: whoAmI);
				return;
			}

			var items = MagicStorageCompat.WithdrawAuthority(heart, p, type, count, prefix);
			pk.Write(true); pk.Write("");
			pk.Write((ushort)items.Count);
			foreach (var it in items) ItemIO.Send(it, pk, writeStack: true, writeFavorite: true);
			pk.Send(toClient: whoAmI);
		}

		static void HandleWithdrawRep(BinaryReader r, int seq)
		{
			var rep = new WithdrawReply { Ok = r.ReadBoolean(), Error = r.ReadString() };
			if (rep.Ok)
			{
				int n = r.ReadUInt16();
				for (int i = 0; i < n; i++) rep.Items.Add(ItemIO.Receive(r, readStack: true, readFavorite: true));
			}
			_replies[seq] = rep;
		}

		// ── 4. 制作单元合成 ──

		static void HandleCraftReq(BinaryReader r, int whoAmI, int seq)
		{
			int hx = r.ReadInt16(), hy = r.ReadInt16();
			int recipeIdx = r.ReadInt32(), amount = r.ReadInt32();
			bool toStorage = r.ReadBoolean();
			int bagN = r.ReadUInt16();
			var bag = new Dictionary<int, int>(bagN);
			for (int i = 0; i < bagN; i++) bag[r.ReadInt32()] = r.ReadInt32();
			if (Main.netMode != NetmodeID.Server) return;

			var p = whoAmI >= 0 && whoAmI < Main.maxPlayers ? Main.player[whoAmI] : null;
			var pk = ModContent.GetInstance<AiTerra>().GetPacket();
			pk.Write(Pk); pk.Write(OpCraftRep); pk.Write(seq);

			if (!MagicStorageCompat.TryGetHeart(hx, hy, out var heart))
			{
				pk.Write(false); pk.Write("heart_not_found");
				pk.Send(toClient: whoAmI);
				return;
			}

			var res = MagicStorageCompat.CraftAuthority(heart, p, recipeIdx, amount, toStorage, bag);
			pk.Write(true); pk.Write("");
			pk.Write(res.Crafted); pk.Write(res.Overflow); pk.Write(res.Stop ?? "");
			pk.Write((ushort)res.ToPlayer.Count);
			foreach (var it in res.ToPlayer) ItemIO.Send(it, pk, writeStack: true, writeFavorite: false);
			pk.Write((ushort)res.Made.Count);
			foreach (var m in res.Made) { pk.Write(m.Name ?? ""); pk.Write(m.Count); pk.Write((short)m.Prefix); }
			pk.Write((ushort)res.UsedFromBag.Count);
			foreach (var kv in res.UsedFromBag) { pk.Write(kv.Key); pk.Write(kv.Value); }
			pk.Send(toClient: whoAmI);
		}

		static void HandleCraftRep(BinaryReader r, int seq)
		{
			var rep = new CraftReply { Ok = r.ReadBoolean(), Error = r.ReadString() };
			if (rep.Ok)
			{
				rep.Crafted = r.ReadInt32();
				rep.Overflow = r.ReadInt32();
				rep.Stop = r.ReadString();
				int pn = r.ReadUInt16();
				for (int i = 0; i < pn; i++) rep.ToPlayer.Add(ItemIO.Receive(r, readStack: true, readFavorite: false));
				int mn = r.ReadUInt16();
				for (int i = 0; i < mn; i++) rep.Made.Add((r.ReadString(), r.ReadInt32(), r.ReadInt16()));
				int bn = r.ReadUInt16();
				for (int i = 0; i < bn; i++) rep.UsedFromBag[r.ReadInt32()] = r.ReadInt32();
			}
			_replies[seq] = rep;
		}

		// ── 5. 制作单元工作台放入/取出 ──

		static void HandleStationDepReq(BinaryReader r, int whoAmI, int seq)
		{
			int cx = r.ReadInt16(), cy = r.ReadInt16();
			var item = ItemIO.Receive(r, readStack: true, readFavorite: false);
			if (Main.netMode != NetmodeID.Server) return;

			var p = whoAmI >= 0 && whoAmI < Main.maxPlayers ? Main.player[whoAmI] : null;
			var pk = ModContent.GetInstance<AiTerra>().GetPacket();
			pk.Write(Pk); pk.Write(OpStationDepRep); pk.Write(seq);
			if (!MagicStorageCompat.TryGetCraftingAccess(cx, cy, out var ca))
			{
				pk.Write(false); pk.Write("crafting_access_not_found");
				pk.Send(toClient: whoAmI);
				return;
			}
			bool ok = MagicStorageCompat.DepositStationAuthority(ca, p, item, out string err);
			pk.Write(ok); pk.Write(err ?? "");
			pk.Send(toClient: whoAmI);
		}

		static void HandleStationDepRep(BinaryReader r, int seq)
		{
			_replies[seq] = new StationReply { Ok = r.ReadBoolean(), Error = r.ReadString() };
		}

		static void HandleStationWdrReq(BinaryReader r, int whoAmI, int seq)
		{
			int cx = r.ReadInt16(), cy = r.ReadInt16();
			int itemType = r.ReadInt32();
			if (Main.netMode != NetmodeID.Server) return;

			var p = whoAmI >= 0 && whoAmI < Main.maxPlayers ? Main.player[whoAmI] : null;
			var pk = ModContent.GetInstance<AiTerra>().GetPacket();
			pk.Write(Pk); pk.Write(OpStationWdrRep); pk.Write(seq);
			if (!MagicStorageCompat.TryGetCraftingAccess(cx, cy, out var ca))
			{
				pk.Write(false); pk.Write("crafting_access_not_found");
				pk.Send(toClient: whoAmI);
				return;
			}
			bool ok = MagicStorageCompat.WithdrawStationAuthority(ca, p, itemType, out var withdrawn, out string err);
			pk.Write(ok); pk.Write(err ?? "");
			if (ok) ItemIO.Send(withdrawn, pk, writeStack: true, writeFavorite: false);
			pk.Send(toClient: whoAmI);
		}

		static void HandleStationWdrRep(BinaryReader r, int seq)
		{
			var rep = new StationReply { Ok = r.ReadBoolean(), Error = r.ReadString() };
			if (rep.Ok) rep.Withdrawn = ItemIO.Receive(r, readStack: true, readFavorite: false);
			_replies[seq] = rep;
		}
	}

	// 换世界时清空 MagicStorage 快照缓存
	public class MagicStorageCacheReset : ModSystem
	{
		public override void ClearWorld() => MagicStorageNet.ClearCache();
		public override void OnWorldUnload() => MagicStorageNet.ClearCache();
	}
}

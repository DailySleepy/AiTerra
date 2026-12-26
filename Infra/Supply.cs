using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Terraria;
using Terraria.ID;
using Terraria.ModLoader;

namespace AiTerra;

// 【缺东西,队友协调补给】(11-12 初版;多 AI 防重改造:服务端权威工单 + 原子认领 + 超时接力 + 自动撤单 + /give 护栏)
// 缺的一方:
//   · 任务报缺(盖房/建场地开工拒绝、建造中途 out_of_material、直通车缺绳/缺水桶)时自动调 Ask
//   · agent 也可 POST /need {"items":[...],"any_of":false}
//   · 服务端分配递增 reqId、去重同人同类活跃单、按空闲/非Boss/距离选定唯一建议主责人(suggested),30 秒无人认领自动接力下一位
// 队友那边(AI 客户端):
//   · 闲着且有货:先向服务端 OpClaim 抢单,收到服务端 OpClaimResult(ok=true) 才启动 GiveJob.StartMany,彻底杜绝多人齐送
//   · 忙或没货:仅 suggested 收到行动型 teammate_needs;其余队友收到旁听提示(passive:true),不诱导全员重复买/合
//   · 也可在去买/合成前 POST /need_claim {"id":N} 占位;直接 POST /give 时自动认领对应工单,若已由队友认领或对方已凑齐则软拦截(allow_duplicate:true 可放行)
//   · 需求方背包增量达标或任务结束时自动广播 OpCancel 全队撤单;认领者失败/超时自动 OpRelease 释放
public class Supply : ModSystem
{
	public const byte NeedPk = 206;
	const byte OpAsk = 1, OpOrderSync = 2, OpClaim = 3, OpClaimResult = 4, OpClaimed = 5, OpRelease = 6, OpProgress = 7, OpCancel = 8;

	const int ResendMs = 60000;
	const long PendingMs = 5 * 60 * 1000;
	const long ClaimTimeoutMs = 90 * 1000;
	const long RelayTimeoutMs = 30 * 1000;
	const long RecentClosedMs = 120 * 1000;
	const long IdleGraceMs = 15000;
	const long MyNeedMs = 30 * 60 * 1000;

	public sealed class OrderItem
	{
		public int Type;
		public int Need;
		public int BaseHave;
		public int Delivered;
	}

	public sealed class NeedOrder
	{
		public int Id;
		public int From;
		public string FromName = "";
		public bool AnyOf;
		public int Suggested = -1;
		public int ClaimedBy = -1;
		public string ClaimedByName = "";
		public bool ClaimIsAuto;
		public string Why = "";
		public long CreatedMs;
		public long UpdatedMs;
		public long ClaimedAtMs;
		public long SuggestedAtMs;
		public long ClosedAtMs;
		public string CloseReason = "";
		public List<OrderItem> Items = new();
		public Dictionary<int, int> ClaimOffer = new();
		public HashSet<int> TriedSuggested = new();

		public string Signature => (AnyOf ? "1|" : "0|") + string.Join(",", Items.OrderBy(x => x.Type).Select(x => x.Type.ToString()));
	}

	static string _lastSig = "";
	static long _lastAskMs;
	public static string LastAsk = "";
	public static string LastBagPull = "";
	static int _pulls;

	// 客户端视图:活跃工单 + 最近关闭工单(120 秒内用于 /give 重复检测)
	static readonly Dictionary<int, NeedOrder> _orders = new();
	static readonly List<NeedOrder> _recentClosed = new();
	// 服务端权威表
	static readonly Dictionary<int, NeedOrder> _serverOrders = new();
	static int _nextServerId = 1;

	// 客户端自动补给状态
	static readonly Dictionary<int, List<(int type, int count)>> _pendingAuto = new();   // orderId -> 待送清单(等空闲或等虚空袋取出)
	static readonly Dictionary<int, List<(int type, int count)>> _claimingAuto = new();  // orderId -> 已发 OpClaim 等服务端回执
	static readonly HashSet<int> _bagTriedOrders = new();
	static readonly HashSet<int> _emittedNeedIds = new();
	static readonly Dictionary<int, int> _emittedSuggestedFor = new();
	static readonly Dictionary<int, (long ms, int count)> _myNeeds = new();

	// HTTP /need_claim 同步等待服务端回执
	static int _claimWaitSeq;
	static readonly ConcurrentDictionary<int, (bool ok, int claimedBy, string claimedName, string reason)> _claimWaitReplies = new();

	static long _idleSinceMs;
	static string _lastRecv = "idle";

	// 从"缺 平台x298(有107块,木头能合80)、木材x40、背包空格x5"这类文字里抠出物品清单。认不出的(背包空格、镐)跳过
	static readonly Regex ItemRe = new(@"([^\s、,，;；:：()（）]+?)\s*[x×]\s*(\d+)", RegexOptions.Compiled);
	static readonly Dictionary<string, int> Alias = new()
	{
		["平台"] = ItemID.WoodPlatform, ["绳"] = ItemID.Rope, ["绳子"] = ItemID.Rope, ["方块"] = ItemID.StoneBlock,
		["石块"] = ItemID.StoneBlock, ["土块"] = ItemID.DirtBlock, ["木材"] = ItemID.Wood, ["木头"] = ItemID.Wood, ["火把"] = ItemID.Torch,
		["水桶"] = ItemID.WaterBucket, ["空桶"] = ItemID.EmptyBucket, ["无底水桶"] = ItemID.BottomlessBucket,
		["rope"] = ItemID.Rope, ["platform"] = ItemID.WoodPlatform, ["stone"] = ItemID.StoneBlock,
	};

	static int Resolve(string name)
	{
		name = (name ?? "").Trim();
		if (Alias.TryGetValue(name, out int a)) return a;
		if (int.TryParse(name, out int id)) return id > 0 && id < ItemLoader.ItemCount ? id : 0;
		int t = HttpServerSystem.ResolveItemNamePublic(name);
		return t > 0 ? t : 0;
	}

	public static List<(int type, int count)> Parse(string text)
	{
		var list = new List<(int type, int count)>();
		if (string.IsNullOrEmpty(text)) return list;
		foreach (Match m in ItemRe.Matches(text))
		{
			int type = Resolve(m.Groups[1].Value);
			if (type <= 0 || !int.TryParse(m.Groups[2].Value, out int n) || n <= 0) continue;
			int i = list.FindIndex(x => x.type == type);
			if (i >= 0) list[i] = (type, Math.Max(list[i].count, n)); else list.Add((type, n));
		}
		return list;
	}

	static string Describe(IEnumerable<(int type, int count)> items) =>
		string.Join("、", items.Select(x => $"{Lang.GetItemNameValue(x.type)}x{x.count}"));

	static string DescribeOrder(NeedOrder o) =>
		string.Join(o.AnyOf ? " 或 " : "、", o.Items.Select(x => $"{Lang.GetItemNameValue(x.Type)}x{Math.Max(0, x.Need - x.Delivered)}"));

	static string ItemsJson(IEnumerable<(int type, int count)> items) =>
		"[" + string.Join(",", items.Select(x => "{\"type\":" + x.type + ",\"name\":\"" + HttpServerSystem.JsonEscPublic(Lang.GetItemNameValue(x.type)) + "\",\"count\":" + x.count + "}")) + "]";

	static string OrderItemsJson(NeedOrder o) =>
		"[" + string.Join(",", o.Items.Select(x =>
			"{\"type\":" + x.Type
			+ ",\"name\":\"" + HttpServerSystem.JsonEscPublic(Lang.GetItemNameValue(x.Type)) + "\""
			+ ",\"count\":" + x.Need
			+ ",\"delivered\":" + x.Delivered
			+ ",\"remaining\":" + Math.Max(0, x.Need - x.Delivered) + "}")) + "]";

	static string PlayerName(int who) => who >= 0 && who < Main.maxPlayers && Main.player[who] != null && !string.IsNullOrEmpty(Main.player[who].name)
		? Main.player[who].name : (who >= 0 ? $"玩家{who}" : "");

	internal static bool INeed(int type) => _myNeeds.TryGetValue(type, out var nd) && EventBus.NowMs() - nd.ms < MyNeedMs
		&& (Main.LocalPlayer == null || HaveAll(Main.LocalPlayer, type) < nd.count);

	static int Have(Player p, int type)
	{
		if (p == null) return 0;
		int s = 0;
		for (int i = 0; i < 58 && i < p.inventory.Length; i++)
		{
			var it = p.inventory[i];
			if (it != null && !it.IsAir && it.type == type && !it.favorited) s += it.stack;
		}
		return s;
	}

	// 背包(含收藏)+ 虚空袋合计,用于核对“收货方手里实际有多少”
	internal static int HaveTotalAll(Player p, int type)
	{
		if (p == null) return 0;
		int s = 0;
		for (int i = 0; i < 58 && i < p.inventory.Length; i++)
		{
			var it = p.inventory[i];
			if (it != null && !it.IsAir && it.type == type) s += it.stack;
		}
		if (p.bank4?.item != null)
		{
			foreach (var it in p.bank4.item)
				if (it != null && !it.IsAir && it.type == type) s += it.stack;
		}
		return s;
	}

	// 自己可送出的数量(背包非收藏 + 虚空袋)
	static int HaveAll(Player p, int type) => Have(p, type) + (VoidBag.Has(p) ? VoidBag.Count(p, type) : 0);

	// 核对某工单对玩家 owner 是否已满足(支持 anyOf 与基线增量)
	internal static bool IsOrderSatisfiedByPlayer(NeedOrder o, Player owner, bool strictCountForAnyOf = false)
	{
		if (o == null || o.Items.Count == 0) return true;
		if (o.AnyOf)
		{
			foreach (var it in o.Items)
			{
				int gain = owner != null && owner.active ? Math.Max(0, HaveTotalAll(owner, it.Type) - it.BaseHave) : 0;
				int got = Math.Max(gain, it.Delivered);
				if (got >= (strictCountForAnyOf ? it.Need : 1)) return true;
			}
			return false;
		}
		foreach (var it in o.Items)
		{
			int gain = owner != null && owner.active ? Math.Max(0, HaveTotalAll(owner, it.Type) - it.BaseHave) : 0;
			if (Math.Max(gain, it.Delivered) < it.Need) return false;
		}
		return true;
	}

	internal static int RemainingForItem(NeedOrder o, OrderItem it, Player owner)
	{
		if (o == null || it == null) return 0;
		if (o.AnyOf && IsOrderSatisfiedByPlayer(o, owner, strictCountForAnyOf: false)) return 0;
		int gain = owner != null && owner.active ? Math.Max(0, HaveTotalAll(owner, it.Type) - it.BaseHave) : 0;
		return Math.Max(0, it.Need - Math.Max(gain, it.Delivered));
	}

	// ───────── 发起需求 ─────────

	public static string Ask(List<(int type, int count)> items, string why) => Ask(items, why, anyOf: false);

	public static string Ask(List<(int type, int count)> items, string why, bool anyOf)
	{
		if (items == null || items.Count == 0 || Main.LocalPlayer == null) return "";
		var p = Main.LocalPlayer;
		long nowMs = EventBus.NowMs();
		foreach (var (t, c) in items)
			_myNeeds[t] = (nowMs, Math.Max(c, _myNeeds.TryGetValue(t, out var old) && nowMs - old.ms < MyNeedMs ? old.count : 0));

		// 先翻自己的虚空袋
		items = PullFromBag(items, why);
		if (Main.netMode != NetmodeID.MultiplayerClient || items.Count == 0) return "";

		string sig = (anyOf ? "1|" : "0|") + string.Join(",", items.OrderBy(x => x.type).Select(x => x.type + ":" + x.count));
		if (sig == _lastSig && nowMs - _lastAskMs < ResendMs) return "";
		_lastSig = sig; _lastAskMs = nowMs;
		LastAsk = Describe(items) + (string.IsNullOrEmpty(why) ? "" : $"({why})");

		var pk = ModContent.GetInstance<AiTerra>().GetPacket();
		pk.Write(NeedPk);
		pk.Write(OpAsk);
		pk.Write((byte)Main.myPlayer);
		pk.Write(anyOf);
		pk.Write((byte)Math.Min(items.Count, 20));
		foreach (var (t, c) in items.Take(20))
		{
			pk.Write(t);
			pk.Write(c);
			pk.Write(HaveTotalAll(p, t));
		}
		pk.Write(why ?? "");
		pk.Send();

		EventBus.Emit("need_sent", "{\"items\":" + ItemsJson(items)
			+ ",\"any_of\":" + (anyOf ? "true" : "false")
			+ ",\"why\":\"" + HttpServerSystem.JsonEscPublic(why ?? "") + "\"}");
		DiagLog.Write($"[supply] 向队友要{(anyOf ? "(任选其一)" : "")} {LastAsk}");
		return LastAsk;
	}

	public static string AskText(string text, string why) => Ask(Parse(text), why, anyOf: false);

	// 取消自己发起的某类工单(例如直通车结束等水桶时)
	public static void CancelMyOrders(Func<NeedOrder, bool> pred, string reason)
	{
		if (Main.netMode != NetmodeID.MultiplayerClient) return;
		foreach (var o in _orders.Values.ToList())
		{
			if (o.From == Main.myPlayer && pred(o))
				SendCancel(o.Id, reason);
		}
	}

	public static void CancelMyBucketOrders(string reason = "直通车已结束等水桶") =>
		CancelMyOrders(o => o.AnyOf && o.Items.Any(i => i.Type is ItemID.WaterBucket or ItemID.EmptyBucket or ItemID.BottomlessBucket), reason);

	static List<(int type, int count)> PullFromBag(List<(int type, int count)> items, string why)
	{
		var p = Main.LocalPlayer;
		if (!VoidBag.Has(p) || VoidBag.IsRunning) return items;
		var need = new Dictionary<int, int>();
		var rest = new List<(int type, int count)>();
		foreach (var (t, c) in items)
		{
			int inBag = VoidBag.Count(p, t);
			if (inBag > 0) need[t] = Math.Min(c, inBag);
			if (c - inBag > 0) rest.Add((t, c - inBag));
		}
		if (need.Count == 0) return items;
		if (!VoidBag.Start("withdraw", "", 0, "", out string vwhy, need))
		{
			DiagLog.Write($"[supply] 虚空袋里有但取不出:{vwhy}");
			return items;
		}
		var got = need.Select(kv => (kv.Key, kv.Value)).ToList();
		LastBagPull = Describe(got); _pulls++;
		EventBus.Emit("bag_supply", "{\"items\":" + ItemsJson(got) + ",\"still_need\":" + ItemsJson(rest) + ",\"why\":\"" + HttpServerSystem.JsonEscPublic(why ?? "") + "\"}");
		DiagLog.Write($"[supply] 先从虚空袋取 {LastBagPull}" + (rest.Count > 0 ? $",还缺 {Describe(rest)} 跟队友要" : ""));
		return rest;
	}

	// ───────── 网络收发(服务端权威仲裁 + 客户端响应) ─────────

	static void WriteOrder(ModPacket pk, NeedOrder o)
	{
		pk.Write(o.Id);
		pk.Write((byte)o.From);
		pk.Write(o.AnyOf);
		pk.Write((sbyte)o.Suggested);
		pk.Write((sbyte)o.ClaimedBy);
		pk.Write(o.ClaimIsAuto);
		pk.Write((byte)o.Items.Count);
		foreach (var it in o.Items)
		{
			pk.Write(it.Type);
			pk.Write(it.Need);
			pk.Write(it.BaseHave);
			pk.Write(it.Delivered);
		}
		pk.Write((byte)o.ClaimOffer.Count);
		foreach (var kv in o.ClaimOffer) { pk.Write(kv.Key); pk.Write(kv.Value); }
		pk.Write(o.Why ?? "");
	}

	static NeedOrder ReadOrder(BinaryReader r)
	{
		var o = new NeedOrder
		{
			Id = r.ReadInt32(),
			From = r.ReadByte(),
			AnyOf = r.ReadBoolean(),
			Suggested = r.ReadSByte(),
			ClaimedBy = r.ReadSByte(),
			ClaimIsAuto = r.ReadBoolean(),
			UpdatedMs = EventBus.NowMs(),
		};
		int n = r.ReadByte();
		for (int i = 0; i < n; i++)
		{
			o.Items.Add(new OrderItem
			{
				Type = r.ReadInt32(),
				Need = r.ReadInt32(),
				BaseHave = r.ReadInt32(),
				Delivered = r.ReadInt32(),
			});
		}
		int on = r.ReadByte();
		for (int i = 0; i < on; i++) o.ClaimOffer[r.ReadInt32()] = r.ReadInt32();
		o.Why = r.ReadString();
		o.FromName = PlayerName(o.From);
		o.ClaimedByName = o.ClaimedBy >= 0 ? PlayerName(o.ClaimedBy) : "";
		return o;
	}

	static void ServerBroadcastOrder(NeedOrder o)
	{
		var pk = ModContent.GetInstance<AiTerra>().GetPacket();
		pk.Write(NeedPk);
		pk.Write(OpOrderSync);
		WriteOrder(pk, o);
		pk.Send(-1);
	}

	static void ServerBroadcastCancel(int id, string reason, int by)
	{
		var pk = ModContent.GetInstance<AiTerra>().GetPacket();
		pk.Write(NeedPk);
		pk.Write(OpCancel);
		pk.Write(id);
		pk.Write((sbyte)by);
		pk.Write(reason ?? "");
		pk.Send(-1);
	}

	static void ServerSendClaimResult(int to, int waitSeq, int orderId, bool ok, int claimedBy, string reason)
	{
		var pk = ModContent.GetInstance<AiTerra>().GetPacket();
		pk.Write(NeedPk);
		pk.Write(OpClaimResult);
		pk.Write(waitSeq);
		pk.Write(orderId);
		pk.Write(ok);
		pk.Write((sbyte)claimedBy);
		pk.Write(reason ?? "");
		pk.Send(to);
	}

	static void ServerBroadcastClaimed(NeedOrder o)
	{
		var pk = ModContent.GetInstance<AiTerra>().GetPacket();
		pk.Write(NeedPk);
		pk.Write(OpClaimed);
		pk.Write(o.Id);
		pk.Write((sbyte)o.ClaimedBy);
		pk.Write(o.ClaimIsAuto);
		pk.Write((byte)o.ClaimOffer.Count);
		foreach (var kv in o.ClaimOffer) { pk.Write(kv.Key); pk.Write(kv.Value); }
		pk.Send(-1);
	}

	static int PickSuggestedOnServer(NeedOrder o)
	{
		var candidates = TeamStatus.ServerAiPlayers(excludeWho: o.From);
		if (candidates.Count == 0)
		{
			for (int i = 0; i < Main.maxPlayers; i++)
				if (i != o.From && Main.player[i] is { active: true, dead: false }) candidates.Add(i);
		}
		if (candidates.Count == 0) return -1;

		var fresh = candidates.Where(i => !o.TriedSuggested.Contains(i)).ToList();
		if (fresh.Count == 0)
		{
			o.TriedSuggested.Clear();
			fresh = candidates;
		}
		int spawnX = Main.spawnTileX, spawnY = Main.spawnTileY;
		int Score(int who)
		{
			string doing = TeamStatus.ServerDoing(who);
			int s = 0;
			if (doing.Contains("Boss")) s += 10000;
			if (doing != "闲着" && doing.Length > 0) s += 1000;
			var pl = Main.player[who];
			if (pl != null)
			{
				int dx = Math.Abs((int)(pl.Center.X / 16f) - spawnX);
				int dy = Math.Abs((int)(pl.Center.Y / 16f) - spawnY);
				s += Math.Min(900, (dx + dy) / 4);
			}
			return s * 256 + who;
		}
		return fresh.OrderBy(Score).First();
	}

	static void SendClaim(int orderId, int waitSeq, bool isAuto, Dictionary<int, int> offer)
	{
		if (Main.netMode != NetmodeID.MultiplayerClient) return;
		var pk = ModContent.GetInstance<AiTerra>().GetPacket();
		pk.Write(NeedPk);
		pk.Write(OpClaim);
		pk.Write(waitSeq);
		pk.Write(orderId);
		pk.Write(isAuto);
		pk.Write((byte)(offer?.Count ?? 0));
		if (offer != null)
			foreach (var kv in offer) { pk.Write(kv.Key); pk.Write(kv.Value); }
		pk.Send();
	}

	static void SendRelease(int orderId, string reason)
	{
		if (Main.netMode != NetmodeID.MultiplayerClient || orderId <= 0) return;
		var pk = ModContent.GetInstance<AiTerra>().GetPacket();
		pk.Write(NeedPk);
		pk.Write(OpRelease);
		pk.Write(orderId);
		pk.Write(reason ?? "");
		pk.Send();
	}

	static void SendProgress(int orderId, int itemType, int delivered)
	{
		if (Main.netMode != NetmodeID.MultiplayerClient || orderId <= 0 || delivered <= 0) return;
		var pk = ModContent.GetInstance<AiTerra>().GetPacket();
		pk.Write(NeedPk);
		pk.Write(OpProgress);
		pk.Write(orderId);
		pk.Write(itemType);
		pk.Write(delivered);
		pk.Send();
	}

	static void SendCancel(int orderId, string reason)
	{
		if (Main.netMode != NetmodeID.MultiplayerClient || orderId <= 0) return;
		var pk = ModContent.GetInstance<AiTerra>().GetPacket();
		pk.Write(NeedPk);
		pk.Write(OpCancel);
		pk.Write(orderId);
		pk.Write(reason ?? "");
		pk.Send();
	}

	public static void Receive(BinaryReader r, int sender)
	{
		byte op = r.ReadByte();
		if (Main.netMode == NetmodeID.Server)
		{
			ReceiveServer(op, r, sender);
			return;
		}
		ReceiveClient(op, r);
	}

	static void ReceiveServer(byte op, BinaryReader r, int sender)
	{
		long now = EventBus.NowMs();
		switch (op)
		{
			case OpAsk:
			{
				_ = r.ReadByte(); // from(以服务端 sender 为准)
				bool anyOf = r.ReadBoolean();
				int n = r.ReadByte();
				var items = new List<OrderItem>(n);
				for (int i = 0; i < n; i++)
				{
					items.Add(new OrderItem { Type = r.ReadInt32(), Need = r.ReadInt32(), BaseHave = r.ReadInt32() });
				}
				string why = r.ReadString();
				if (items.Count == 0 || sender < 0 || sender >= Main.maxPlayers) return;

				string sig = (anyOf ? "1|" : "0|") + string.Join(",", items.OrderBy(x => x.Type).Select(x => x.Type.ToString()));
				// 同人同类活跃单去重合并(防止 Hellevator 每 60 秒重发引发全队二次轰炸)
				var existing = _serverOrders.Values.FirstOrDefault(o => o.From == sender && o.Signature == sig && now - o.CreatedMs < PendingMs);
				if (existing != null)
				{
					existing.UpdatedMs = now;
					if (!string.IsNullOrEmpty(why)) existing.Why = why;
					foreach (var ni in items)
					{
						var oi = existing.Items.FirstOrDefault(x => x.Type == ni.Type);
						if (oi != null) oi.Need = Math.Max(oi.Need, ni.Need);
					}
					if (existing.ClaimedBy < 0 && now - existing.SuggestedAtMs >= RelayTimeoutMs)
					{
						if (existing.Suggested >= 0) existing.TriedSuggested.Add(existing.Suggested);
						existing.Suggested = PickSuggestedOnServer(existing);
						existing.SuggestedAtMs = now;
						ServerBroadcastOrder(existing);
					}
					return;
				}

				var order = new NeedOrder
				{
					Id = _nextServerId++,
					From = sender,
					FromName = PlayerName(sender),
					AnyOf = anyOf,
					Items = items,
					Why = why,
					CreatedMs = now,
					UpdatedMs = now,
				};
				order.Suggested = PickSuggestedOnServer(order);
				order.SuggestedAtMs = now;
				_serverOrders[order.Id] = order;
				ServerBroadcastOrder(order);
				return;
			}
			case OpClaim:
			{
				int waitSeq = r.ReadInt32();
				int id = r.ReadInt32();
				bool isAuto = r.ReadBoolean();
				int on = r.ReadByte();
				var offer = new Dictionary<int, int>();
				for (int i = 0; i < on; i++) offer[r.ReadInt32()] = r.ReadInt32();

				if (!_serverOrders.TryGetValue(id, out var order))
				{
					ServerSendClaimResult(sender, waitSeq, id, false, -1, "order_closed");
					return;
				}
				if (order.From == sender)
				{
					ServerSendClaimResult(sender, waitSeq, id, false, -1, "cannot_claim_own");
					return;
				}
				// 认领人离线或超时,自动失效允许接手
				if (order.ClaimedBy >= 0 && (Main.player[order.ClaimedBy]?.active != true || now - order.ClaimedAtMs > ClaimTimeoutMs))
				{
					order.ClaimedBy = -1;
					order.ClaimOffer.Clear();
				}
				if (order.ClaimedBy >= 0 && order.ClaimedBy != sender)
				{
					ServerSendClaimResult(sender, waitSeq, id, false, order.ClaimedBy, "already_claimed");
					return;
				}
				order.ClaimedBy = sender;
				order.ClaimedByName = PlayerName(sender);
				order.ClaimIsAuto = isAuto;
				order.ClaimedAtMs = now;
				order.UpdatedMs = now;
				order.ClaimOffer = offer;
				ServerSendClaimResult(sender, waitSeq, id, true, sender, isAuto ? "auto" : "manual");
				ServerBroadcastClaimed(order);
				return;
			}
			case OpRelease:
			{
				int id = r.ReadInt32();
				_ = r.ReadString();
				if (!_serverOrders.TryGetValue(id, out var order) || order.ClaimedBy != sender) return;
				order.ClaimedBy = -1;
				order.ClaimedByName = "";
				order.ClaimOffer.Clear();
				order.TriedSuggested.Add(sender);
				order.Suggested = PickSuggestedOnServer(order);
				order.SuggestedAtMs = now;
				order.UpdatedMs = now;
				ServerBroadcastOrder(order);
				return;
			}
			case OpProgress:
			{
				int id = r.ReadInt32();
				int itemType = r.ReadInt32();
				int delivered = r.ReadInt32();
				if (!_serverOrders.TryGetValue(id, out var order)) return;
				var oi = order.Items.FirstOrDefault(x => x.Type == itemType);
				if (oi != null) oi.Delivered += Math.Max(0, delivered);
				order.UpdatedMs = now;
				var owner = order.From >= 0 && order.From < Main.maxPlayers ? Main.player[order.From] : null;
				if (IsOrderSatisfiedByPlayer(order, owner, strictCountForAnyOf: false))
				{
					_serverOrders.Remove(id);
					ServerBroadcastCancel(id, "fulfilled", sender);
				}
				else
				{
					// 部分送达:如果原本承诺这一批已送完,释放认领允许其他队友补齐剩余缺口
					if (order.ClaimedBy == sender)
					{
						order.ClaimedBy = -1;
						order.ClaimedByName = "";
						order.ClaimOffer.Clear();
						order.Suggested = PickSuggestedOnServer(order);
						order.SuggestedAtMs = now;
					}
					ServerBroadcastOrder(order);
				}
				return;
			}
			case OpCancel:
			{
				int id = r.ReadInt32();
				string reason = r.ReadString();
				if (_serverOrders.Remove(id))
					ServerBroadcastCancel(id, reason, sender);
				return;
			}
		}
	}

	static void ReceiveClient(byte op, BinaryReader r)
	{
		switch (op)
		{
			case OpOrderSync:
			{
				var o = ReadOrder(r);
				bool existed = _orders.TryGetValue(o.Id, out var prev);
				o.CreatedMs = existed ? prev.CreatedMs : EventBus.NowMs();
				_orders[o.Id] = o;
				if (o.From == Main.myPlayer) return;
				if (o.ClaimedBy >= 0 && o.ClaimedBy != Main.myPlayer)
				{
					_pendingAuto.Remove(o.Id);
					_claimingAuto.Remove(o.Id);
					return;
				}
				OnOrderForMate(o, retry: false);
				return;
			}
			case OpClaimResult:
			{
				int waitSeq = r.ReadInt32();
				int id = r.ReadInt32();
				bool ok = r.ReadBoolean();
				int claimedBy = r.ReadSByte();
				string reason = r.ReadString();
				if (waitSeq > 0)
				{
					_claimWaitReplies[waitSeq] = (ok, claimedBy, PlayerName(claimedBy), reason);
				}
				if (_claimingAuto.Remove(id, out var offer))
				{
					if (!ok)
					{
						_pendingAuto.Remove(id);
						DiagLog.Write($"[supply] 工单 #{id} 抢单未中({reason},归属:{PlayerName(claimedBy)}),跳过自动送货");
						return;
					}
					if (_orders.TryGetValue(id, out var o))
					{
						o.ClaimedBy = Main.myPlayer;
						o.ClaimedByName = Main.LocalPlayer?.name ?? "";
						o.ClaimIsAuto = true;
						StartAutoDeliveryAfterClaim(o, offer);
					}
				}
				return;
			}
			case OpClaimed:
			{
				int id = r.ReadInt32();
				int claimedBy = r.ReadSByte();
				bool isAuto = r.ReadBoolean();
				int on = r.ReadByte();
				var offer = new Dictionary<int, int>();
				for (int i = 0; i < on; i++) offer[r.ReadInt32()] = r.ReadInt32();
				if (_orders.TryGetValue(id, out var o))
				{
					o.ClaimedBy = claimedBy;
					o.ClaimedByName = PlayerName(claimedBy);
					o.ClaimIsAuto = isAuto;
					o.ClaimedAtMs = EventBus.NowMs();
					o.ClaimOffer = offer;
					if (claimedBy != Main.myPlayer)
					{
						_pendingAuto.Remove(id);
						_claimingAuto.Remove(id);
						if (o.From != Main.myPlayer && AgentNetwork.CanAutomate)
						{
							EventBus.Emit("need_claimed", "{\"req_id\":" + id
								+ ",\"from\":\"" + HttpServerSystem.JsonEscPublic(o.FromName) + "\""
								+ ",\"claimed_by\":\"" + HttpServerSystem.JsonEscPublic(o.ClaimedByName) + "\""
								+ ",\"auto\":" + (isAuto ? "true" : "false")
								+ ",\"items\":" + OrderItemsJson(o) + "}");
						}
					}
				}
				return;
			}
			case OpCancel:
			{
				int id = r.ReadInt32();
				int by = r.ReadSByte();
				string reason = r.ReadString();
				_pendingAuto.Remove(id);
				_claimingAuto.Remove(id);
				_bagTriedOrders.Remove(id);
				if (_orders.Remove(id, out var o))
				{
					o.ClosedAtMs = EventBus.NowMs();
					o.CloseReason = reason;
					_recentClosed.Add(o);
					if (_recentClosed.Count > 32) _recentClosed.RemoveAt(0);
					// 若本机正在自动送这一单且还没把东西扔出去,立刻停止省得白跑
					if (GiveJob.IsRunning && GiveJob.ActiveSupplyOrderId == id && GiveJob.IsAutoSupply && GiveJob.GivenCount == 0)
						GiveJob.Stop($"补给工单 #{id} 已取消({reason})");
					if (o.From != Main.myPlayer && AgentNetwork.CanAutomate)
					{
						EventBus.Emit("need_cancelled", "{\"req_id\":" + id
							+ ",\"from\":\"" + HttpServerSystem.JsonEscPublic(o.FromName) + "\""
							+ ",\"by\":\"" + HttpServerSystem.JsonEscPublic(PlayerName(by)) + "\""
							+ ",\"reason\":\"" + HttpServerSystem.JsonEscPublic(reason) + "\"}");
					}
					DiagLog.Write($"[supply] 工单 #{id}({o.FromName} {DescribeOrder(o)}) 已关闭:{reason}");
				}
				return;
			}
		}
	}

	// ───────── 队友端自动送货与事件分流 ─────────

	static void OnOrderForMate(NeedOrder o, bool retry)
	{
		var p = Main.LocalPlayer;
		if (p == null || !p.active) return;
		if (o.ClaimedBy >= 0 && o.ClaimedBy != Main.myPlayer) return;
		if (_claimingAuto.ContainsKey(o.Id)) return;

		string name = o.FromName;
		if (!AgentNetwork.CanAutomate)
		{
			if (!retry && _emittedNeedIds.Add(o.Id))
				Main.NewText($"[补给] {name} 缺 {DescribeOrder(o)}", 255, 220, 120);
			return;
		}

		// 实时核对收货方同步过来的背包:若对方已经凑齐(增量满足),不送并上报取消
		var owner = o.From >= 0 && o.From < Main.maxPlayers ? Main.player[o.From] : null;
		if (owner != null && owner.active && IsOrderSatisfiedByPlayer(o, owner, strictCountForAnyOf: false))
		{
			_pendingAuto.Remove(o.Id);
			if (!retry) DiagLog.Write($"[supply] 工单 #{o.Id} {name} 背包里已经凑齐,不重复送");
			return;
		}

		var can = BuildCanGive(p, o, owner);
		var mine = new List<(int type, int count)>();
		foreach (var it in o.Items)
		{
			int rem = RemainingForItem(o, it, owner);
			if (rem <= 0) continue;
			int avail = _bagTriedOrders.Contains(o.Id) ? Have(p, it.Type) : HaveAll(p, it.Type);
			if (avail > 0 && INeed(it.Type)) mine.Add((it.Type, Math.Min(rem, avail)));
		}

		string busy = BusyNow();
		if (busy.Length == 0)
		{
			long idleMs = _idleSinceMs > 0 ? EventBus.NowMs() - _idleSinceMs : 0;
			if (idleMs < IdleGraceMs) busy = $"刚空下来 {idleMs / 1000} 秒(连续空 {IdleGraceMs / 1000} 秒才自动送)";
		}
		if (busy.Length == 0 && FightBreak.BossInPlay(p, out NPC boss))
			busy = "boss 在场(" + boss.TypeName + ")";

		bool amSuggested = o.Suggested < 0 || o.Suggested == Main.myPlayer;
		string suggestedName = o.Suggested >= 0 ? PlayerName(o.Suggested) : "";

		if (can.Count == 0 || busy.Length > 0 || p.dead)
		{
			string reason = can.Count == 0 ? (mine.Count > 0 ? $"{Describe(mine)} 我自己也在缺" : "身上一样都没有") : p.dead ? "死了" : "在忙:" + busy;
			if (can.Count > 0)
			{
				_pendingAuto[o.Id] = can;
				reason += ",空下来会抢单送";
			}
			else
			{
				_pendingAuto.Remove(o.Id);
			}
			// 仅首次收到该工单、或轮换接力到我成为新的 suggested 时推一次事件,不重复轰炸
			bool shouldEmit = !retry && (!_emittedNeedIds.Contains(o.Id) || (amSuggested && (!_emittedSuggestedFor.TryGetValue(o.Id, out int lastSug) || lastSug != Main.myPlayer)));
			if (shouldEmit)
			{
				_emittedNeedIds.Add(o.Id);
				if (amSuggested) _emittedSuggestedFor[o.Id] = Main.myPlayer;
				EmitTeammateNeeds(o, can, reason, amSuggested, suggestedName);
				DiagLog.Write($"[supply] 工单 #{o.Id} {name} 缺 {DescribeOrder(o)},没自动送:{reason}(suggested={(amSuggested ? "我" : suggestedName)})");
			}
			return;
		}

		// 可以自动送:先向服务端原子认领,收到 OpClaimResult(ok=true) 再真正出发
		var offerDict = can.ToDictionary(x => x.type, x => x.count);
		_claimingAuto[o.Id] = can;
		_pendingAuto.Remove(o.Id);
		SendClaim(o.Id, waitSeq: 0, isAuto: true, offerDict);
		DiagLog.Write($"[supply] 工单 #{o.Id} 尝试抢单自动送 {name}: {Describe(can)}");
	}

	static List<(int type, int count)> BuildCanGive(Player p, NeedOrder o, Player owner)
	{
		var can = new List<(int type, int count)>();
		foreach (var it in o.Items)
		{
			int rem = RemainingForItem(o, it, owner);
			if (rem <= 0) continue;
			if (INeed(it.Type)) continue;
			int avail = _bagTriedOrders.Contains(o.Id) ? Have(p, it.Type) : HaveAll(p, it.Type);
			int give = Math.Min(rem, avail);
			if (give <= 0) continue;
			can.Add((it.Type, give));
			// anyOf(如水桶/空桶/无底水桶):只挑手里有的第一种送即可,不要三种一起塞给队友
			if (o.AnyOf) break;
		}
		return can;
	}

	static void EmitTeammateNeeds(NeedOrder o, List<(int type, int count)> can, string reason, bool amSuggested, string suggestedName)
	{
		string ev = "{\"req_id\":" + o.Id
			+ ",\"from\":\"" + HttpServerSystem.JsonEscPublic(o.FromName) + "\""
			+ ",\"needs\":" + OrderItemsJson(o)
			+ ",\"any_of\":" + (o.AnyOf ? "true" : "false")
			+ ",\"can_give\":" + ItemsJson(can)
			+ ",\"why\":\"" + HttpServerSystem.JsonEscPublic(o.Why) + "\""
			+ ",\"auto\":false"
			+ ",\"suggested\":" + (amSuggested ? "true" : "false")
			+ ",\"suggested_name\":\"" + HttpServerSystem.JsonEscPublic(suggestedName) + "\""
			+ ",\"passive\":" + (!amSuggested ? "true" : "false")
			+ ",\"claimed_by\":\"" + HttpServerSystem.JsonEscPublic(o.ClaimedByName) + "\""
			+ ",\"reason\":\"" + HttpServerSystem.JsonEscPublic(reason) + "\"}";
		EventBus.Emit("teammate_needs", ev);
	}

	static void StartAutoDeliveryAfterClaim(NeedOrder o, List<(int type, int count)> can)
	{
		var p = Main.LocalPlayer;
		if (p == null || !p.active || p.dead) { SendRelease(o.Id, "player_unavailable"); return; }

		// 要给的东西有一部分在虚空袋里:先取出来,取完再送
		var fromBag = new Dictionary<int, int>();
		foreach (var (t, c) in can) { int lack = c - Have(p, t); if (lack > 0) fromBag[t] = lack; }
		if (fromBag.Count > 0 && !_bagTriedOrders.Contains(o.Id))
		{
			_bagTriedOrders.Add(o.Id);
			if (VoidBag.Start("withdraw", "", 0, "", out string vwhy, fromBag))
			{
				_pendingAuto[o.Id] = can;
				DiagLog.Write($"[supply] 工单 #{o.Id} 已抢单,先从虚空袋取 {Describe(fromBag.Select(kv => (kv.Key, kv.Value)))} 再送");
				return;
			}
			DiagLog.Write($"[supply] 虚空袋取不出:{vwhy},改送身上的");
			can = can.Select(x => (x.type, count: Math.Min(x.count, Have(p, x.type)))).Where(x => x.count > 0).ToList();
			if (can.Count == 0)
			{
				SendRelease(o.Id, "void_bag_withdraw_failed");
				return;
			}
		}

		if (!GiveJob.StartMany(o.From, can, out string gwhy, supplyOrderId: o.Id))
		{
			SendRelease(o.Id, "give_start_failed:" + gwhy);
			return;
		}
		EventBus.Emit("auto_supply", "{\"req_id\":" + o.Id
			+ ",\"from\":\"" + HttpServerSystem.JsonEscPublic(o.FromName) + "\""
			+ ",\"needs\":" + OrderItemsJson(o)
			+ ",\"can_give\":" + ItemsJson(can)
			+ ",\"why\":\"" + HttpServerSystem.JsonEscPublic(o.Why) + "\",\"auto\":true}");
		DiagLog.Write($"[supply] 工单 #{o.Id} 已认领,自动送 {o.FromName}: {Describe(can)}");
	}

	// ───────── 给 GiveJob 的防重护栏与回调 ─────────

	// 检查手动 /give 是否属于“重复补给”。返回 true = 命中重复且应软拦截
	public static bool CheckDuplicateGive(int toPlayer, int itemType, int count, out string blockReason, out int matchOrderId, out int remainingNeed)
	{
		blockReason = "";
		matchOrderId = 0;
		remainingNeed = 0;
		if (Main.netMode != NetmodeID.MultiplayerClient || toPlayer < 0 || toPlayer >= Main.maxPlayers) return false;
		var target = Main.player[toPlayer];
		long now = EventBus.NowMs();

		// 1. 先查活跃工单
		foreach (var o in _orders.Values)
		{
			if (o.From != toPlayer) continue;
			var oi = o.Items.FirstOrDefault(x => x.Type == itemType);
			if (oi == null) continue;

			int rem = RemainingForItem(o, oi, target);
			if (rem <= 0)
			{
				string nm = Lang.GetItemNameValue(itemType);
				blockReason = $"duplicate_supply: {o.FromName} 的补给工单 #{o.Id}({DescribeOrder(o)}) 已由背包增量满足(对方现持有 {HaveTotalAll(target, itemType)} 个 {nm}),无需重复送。若确需额外再给,请加 \"allow_duplicate\":true 重发";
				return true;
			}
			if (o.ClaimedBy >= 0 && o.ClaimedBy != Main.myPlayer)
			{
				int claimedQty = o.ClaimOffer.TryGetValue(itemType, out int cq) ? cq : (o.AnyOf || o.ClaimOffer.Count == 0 ? rem : 0);
				if (o.AnyOf || claimedQty >= rem)
				{
					blockReason = $"duplicate_supply: 队友「{o.ClaimedByName}」已认领 {o.FromName} 的补给工单 #{o.Id} 并正在送货(还差 {rem} 个),无需重复送。若确需额外再给,请加 \"allow_duplicate\":true 重发";
					return true;
				}
				// 对方仅承诺部分数量,仍有剩余缺口 → 放行补差
				remainingNeed = Math.Max(0, rem - claimedQty);
				return false;
			}
			// 无人认领(或正是我自己认领的) → 放行并关联此工单
			matchOrderId = o.Id;
			remainingNeed = rem;
			return false;
		}

		// 2. 再查最近 120 秒内刚满足/关闭的工单(防止 A 刚送到、B 买完手慢一拍紧接着再塞一份)
		for (int i = _recentClosed.Count - 1; i >= 0; i--)
		{
			var c = _recentClosed[i];
			if (now - c.ClosedAtMs > RecentClosedMs) continue;
			if (c.From != toPlayer) continue;
			if (!c.Items.Any(x => x.Type == itemType)) continue;
			if (c.CloseReason is not ("fulfilled" or "satisfied")) continue;
			string nm = Lang.GetItemNameValue(itemType);
			long sec = Math.Max(1, (now - c.ClosedAtMs) / 1000);
			blockReason = $"duplicate_supply: {c.FromName} 的补给工单 #{c.Id}({nm}) 在 {sec} 秒前刚已满足(对方现持有 {HaveTotalAll(target, itemType)} 个 {nm}),无需重复送。若确需额外再给,请加 \"allow_duplicate\":true 重发";
			return true;
		}
		return false;
	}

	// 手动 /give 放行且命中未认领工单时自动替其认领,第一时间通知全队别再重复买/送
	public static void AutoClaimForManualGive(int orderId, int itemType, int count)
	{
		if (orderId <= 0 || Main.netMode != NetmodeID.MultiplayerClient) return;
		if (_orders.TryGetValue(orderId, out var o) && o.ClaimedBy < 0)
		{
			o.ClaimedBy = Main.myPlayer;
			o.ClaimedByName = Main.LocalPlayer?.name ?? "";
			o.ClaimIsAuto = false;
			var offer = new Dictionary<int, int> { [itemType] = Math.Max(1, count) };
			SendClaim(orderId, waitSeq: 0, isAuto: false, offer);
			DiagLog.Write($"[supply] 手动 /give 自动认领补给工单 #{orderId}({Lang.GetItemNameValue(itemType)} x{count})");
		}
	}

	public static void OnGiveItemDelivered(int orderId, int itemType, int delivered)
	{
		if (orderId <= 0 || delivered <= 0) return;
		SendProgress(orderId, itemType, delivered);
	}

	public static void OnGiveFailed(int orderId, string reason)
	{
		if (orderId <= 0) return;
		SendRelease(orderId, reason);
	}

	// ───────── 主循环 ─────────

	public override void OnWorldUnload()
	{
		_orders.Clear();
		_recentClosed.Clear();
		_serverOrders.Clear();
		_pendingAuto.Clear();
		_claimingAuto.Clear();
		_bagTriedOrders.Clear();
		_emittedNeedIds.Clear();
		_emittedSuggestedFor.Clear();
		_myNeeds.Clear();
		_claimWaitReplies.Clear();
		_nextServerId = 1;
		_idleSinceMs = 0;
		RescueNpc.OnWorldUnload();
		SupplyWatch.Reset();
	}

	static string BusyNow()
	{
		var tasks = TaskWatcher.Running();
		tasks.RemoveAll(t => t is "receive" || t == "void_bag" && !VoidBag.IsRunning);
		return tasks.Count > 0 ? string.Join(",", tasks) : RecedingNav.Active ? "寻路" : GiveJob.IsRunning || GiveJob.RecvRunning ? "在交易" : VoidBag.IsRunning ? "开虚空袋" : "";
	}

	public override void PostUpdateEverything()
	{
		if (Main.netMode == NetmodeID.Server)
		{
			if (Main.GameUpdateCount % 60 == 0) ServerTick();
			return;
		}
		if (Main.netMode != NetmodeID.MultiplayerClient) return;

		// 半秒看一次连续空闲时间
		if (Main.GameUpdateCount % 30 == 0 && AgentNetwork.CanAutomate)
		{
			bool idle = BusyNow().Length == 0 && Main.LocalPlayer is { dead: false };
			if (!idle) _idleSinceMs = 0;
			else if (_idleSinceMs == 0) _idleSinceMs = EventBus.NowMs();
		}

		// 每秒巡检客户端工单
		if (Main.GameUpdateCount % 60 == 0) ClientTick();

		// 收完一单通知 agent
		if (GiveJob.RecvOutcome != _lastRecv)
		{
			_lastRecv = GiveJob.RecvOutcome;
			long askAge = _lastAskMs > 0 ? EventBus.NowMs() - _lastAskMs : -1;
			string asked = askAge >= 0 && askAge <= PendingMs ? LastAsk : "";
			if (_lastRecv == "done")
			{
				EventBus.Emit("supply_arrived", "{\"reason\":\"" + HttpServerSystem.JsonEscPublic(GiveJob.RecvReason) + "\",\"asked\":\"" + HttpServerSystem.JsonEscPublic(asked)
					+ "\",\"asked_age_s\":" + (asked.Length > 0 ? askAge / 1000 : -1) + "}");
				CheckOwnOrdersSatisfied();
			}
		}
	}

	static void ServerTick()
	{
		if (_serverOrders.Count == 0) return;
		long now = EventBus.NowMs();
		foreach (var o in _serverOrders.Values.ToList())
		{
			var owner = o.From >= 0 && o.From < Main.maxPlayers ? Main.player[o.From] : null;
			if (owner == null || !owner.active || now - o.CreatedMs > PendingMs)
			{
				_serverOrders.Remove(o.Id);
				ServerBroadcastCancel(o.Id, owner?.active != true ? "requester_offline" : "expired", -1);
				continue;
			}
			// 认领人掉线或超时:释放认领并轮换下一位建议主责人
			if (o.ClaimedBy >= 0 && (Main.player[o.ClaimedBy]?.active != true || now - o.ClaimedAtMs > ClaimTimeoutMs))
			{
				int oldClaimer = o.ClaimedBy;
				o.ClaimedBy = -1;
				o.ClaimedByName = "";
				o.ClaimOffer.Clear();
				o.TriedSuggested.Add(oldClaimer);
				o.Suggested = PickSuggestedOnServer(o);
				o.SuggestedAtMs = now;
				ServerBroadcastOrder(o);
				continue;
			}
			// 无人认领且当前建议主责人超时 30 秒无动作 → 自动接力给下一名候选 AI
			if (o.ClaimedBy < 0 && now - o.SuggestedAtMs >= RelayTimeoutMs)
			{
				int prevSug = o.Suggested;
				if (prevSug >= 0) o.TriedSuggested.Add(prevSug);
				int nextSug = PickSuggestedOnServer(o);
				o.SuggestedAtMs = now;
				if (nextSug != prevSug && nextSug >= 0)
				{
					o.Suggested = nextSug;
					ServerBroadcastOrder(o);
				}
			}
		}
	}

	static void ClientTick()
	{
		long now = EventBus.NowMs();
		_recentClosed.RemoveAll(c => now - c.ClosedAtMs > RecentClosedMs);

		// 1. 需求方核对自己的活跃工单是否已满足 → 自动广播撤单
		CheckOwnOrdersSatisfied();

		// 2. 自己已抢单且正在等虚空袋取出 → 袋子关了立刻开送
		foreach (var kv in _pendingAuto.ToList())
		{
			if (!_orders.TryGetValue(kv.Key, out var o) || Main.player[o.From]?.active != true)
			{
				_pendingAuto.Remove(kv.Key);
				continue;
			}
			if (o.ClaimedBy == Main.myPlayer)
			{
				if (!VoidBag.IsRunning)
				{
					_pendingAuto.Remove(kv.Key);
					StartAutoDeliveryAfterClaim(o, kv.Value);
				}
				return;
			}
			if (o.ClaimedBy >= 0) { _pendingAuto.Remove(kv.Key); continue; }
			// 还没抢单的挂起项:空下来了重新尝试
			OnOrderForMate(o, retry: true);
			break;
		}
	}

	static void CheckOwnOrdersSatisfied()
	{
		var me = Main.LocalPlayer;
		if (me == null || !me.active || GiveJob.RecvRunning) return;
		foreach (var o in _orders.Values.ToList())
		{
			if (o.From != Main.myPlayer) continue;
			if (IsOrderSatisfiedByPlayer(o, me, strictCountForAnyOf: false))
			{
				DiagLog.Write($"[supply] 自己的补给工单 #{o.Id}({DescribeOrder(o)}) 已凑齐,自动向全队撤单");
				SendCancel(o.Id, "satisfied");
			}
		}
	}

	// 任务结束时(TaskWatcher 的 task_done)按原因自动要:"缺 xxx"、out_of_material:rope/platform/stone
	public static void OnTaskDone(string task, string outcome, string reason)
	{
		if (Main.netMode != NetmodeID.MultiplayerClient || task is "give" or "receive") return;
		outcome ??= ""; reason ??= "";
		var items = Parse(LackSegments(reason));
		if (items.Count == 0 && outcome.StartsWith("out_of_material:"))
		{
			string what = outcome.Substring("out_of_material:".Length);
			int type = what == "rope" ? ItemID.Rope : what == "platform" ? ItemID.WoodPlatform : what == "stone" ? ItemID.StoneBlock : 0;
			if (type > 0) items.Add((type, what == "rope" ? 200 : 300));
		}
		if (items.Count > 0) Ask(items, $"{task} {outcome}", anyOf: false);
	}

	internal static string LackSegments(string reason)
	{
		if (string.IsNullOrEmpty(reason) || reason.IndexOf('缺') < 0) return "";
		var sb = new StringBuilder();
		int i = 0;
		while ((i = reason.IndexOf('缺', i)) >= 0)
		{
			int depth = 0, j = i + 1;
			for (; j < reason.Length; j++)
			{
				char c = reason[j];
				if (c is '(' or '（') depth++;
				else if (c is ')' or '）') { if (depth > 0) depth--; }
				else if (c is ';' or '；' or '。' or '\n' or '\r' or '|') break;
				else if (depth == 0 && c is ',' or '，') break;
			}
			sb.Append(reason, i + 1, j - i - 1).Append('、');
			i = j;
		}
		return sb.ToString();
	}

	// ───────── HTTP 路由: /need, /needs, /need_claim ─────────

	internal static bool Handles(string path) => path is "/need" or "/needs" or "/need_claim";

	internal static (int Status, string Body) Dispatch(string path, string payload)
	{
		if (path == "/needs") return DispatchList();
		if (path == "/need_claim") return DispatchClaim(payload);
		return DispatchAsk(payload);
	}

	static (int Status, string Body) DispatchList()
	{
		bool ok = HttpServerSystem.OnMain(() =>
		{
			long now = EventBus.NowMs();
			var active = _orders.Values.OrderBy(o => o.Id).Select(o =>
			{
				var owner = o.From >= 0 && o.From < Main.maxPlayers ? Main.player[o.From] : null;
				return new
				{
					id = o.Id,
					from = o.FromName,
					any_of = o.AnyOf,
					why = o.Why,
					suggested = o.Suggested >= 0 ? PlayerName(o.Suggested) : "",
					suggested_me = o.Suggested == Main.myPlayer,
					claimed_by = o.ClaimedByName,
					claimed_by_me = o.ClaimedBy == Main.myPlayer,
					age_s = (now - o.CreatedMs) / 1000,
					items = o.Items.Select(x => new
					{
						type = x.Type,
						name = Lang.GetItemNameValue(x.Type),
						need = x.Need,
						delivered = x.Delivered,
						remaining = RemainingForItem(o, x, owner),
					}).ToList(),
				};
			}).ToList();
			return Day2Http.Ok(new { ok = true, active, my_last_ask = LastAsk });
		}, out var res, timeoutMs: 2500);
		return ok ? res : Day2Http.Fail("game_busy", 503);
	}

	static (int Status, string Body) DispatchClaim(string payload)
	{
		int id = 0;
		bool release = false;
		try
		{
			using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(payload) ? "{}" : payload);
			var o = doc.RootElement;
			if (o.TryGetProperty("id", out var iv) && iv.TryGetInt32(out int v)) id = v;
			else if (o.TryGetProperty("req_id", out var rv) && rv.TryGetInt32(out int v2)) id = v2;
			if (o.TryGetProperty("release", out var rel) && rel.ValueKind == JsonValueKind.True) release = true;
		}
		catch (Exception e) { return Day2Http.Fail("bad_json", 400, e.Message); }

		if (Main.netMode != NetmodeID.MultiplayerClient)
			return Day2Http.Fail("not_multiplayer", 409, "联机时才能认领队友补给工单");

		if (release)
		{
			bool okRel = HttpServerSystem.OnMain(() =>
			{
				if (id <= 0)
					id = _orders.Values.FirstOrDefault(x => x.ClaimedBy == Main.myPlayer)?.Id ?? 0;
				if (id <= 0) return false;
				SendRelease(id, "agent_released");
				return true;
			}, out bool released, 2500);
			if (!okRel) return Day2Http.Fail("game_busy", 503);
			return released
				? Day2Http.Ok(new { ok = true, id, released = true })
				: Day2Http.Fail("not_found", 404, "没有找到可释放的补给工单");
		}

		int waitSeq = System.Threading.Interlocked.Increment(ref _claimWaitSeq);
		bool okSend = HttpServerSystem.OnMain(() =>
		{
			if (id <= 0)
			{
				var pick = _orders.Values.Where(x => x.From != Main.myPlayer && x.ClaimedBy < 0)
					.OrderByDescending(x => x.Suggested == Main.myPlayer)
					.ThenByDescending(x => x.Id)
					.FirstOrDefault();
				if (pick == null) return -1;
				id = pick.Id;
			}
			if (!_orders.TryGetValue(id, out var order)) return -2;
			var offer = order.Items.ToDictionary(x => x.Type, x => x.Need);
			SendClaim(id, waitSeq, isAuto: false, offer);
			return id;
		}, out int targetId, 2500);
		if (!okSend) return Day2Http.Fail("game_busy", 503);
		if (targetId == -1) return Day2Http.Fail("no_open_need", 404, "当前没有待认领的队友补给工单");
		if (targetId == -2) return Day2Http.Fail("not_found", 404, $"找不到活跃补给工单 #{id}(可能已满足或取消)");

		var sw = System.Diagnostics.Stopwatch.StartNew();
		while (sw.ElapsedMilliseconds < 3000)
		{
			if (_claimWaitReplies.TryRemove(waitSeq, out var rep))
			{
				if (rep.ok)
					return Day2Http.Ok(new { ok = true, id = targetId, claimed = true, note = "已抢单锁定,可以放心去买/合成并用 /give 送达" });
				return Day2Http.Fail(rep.reason, 409, new
				{
					id = targetId,
					claimed = false,
					claimed_by = rep.claimedName,
					detail = rep.reason == "already_claimed"
						? $"工单 #{targetId} 已被队友「{rep.claimedName}」认领,请勿重复购买或送货"
						: $"工单 #{targetId} 无法认领:{rep.reason}"
				});
			}
			System.Threading.Thread.Sleep(15);
		}
		return Day2Http.Fail("server_timeout", 503, "等待服务端认领回执超时");
	}

	static (int Status, string Body) DispatchAsk(string payload)
	{
		var items = new List<(int type, int count)>();
		string why = "agent 要的";
		bool anyOf = false;
		try
		{
			using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(payload) ? "{}" : payload);
			var o = doc.RootElement;
			if (o.TryGetProperty("text", out var tv) && tv.ValueKind == JsonValueKind.String) items = Parse(tv.GetString());
			if (o.TryGetProperty("items", out var iv) && iv.ValueKind == JsonValueKind.Array)
				foreach (var e in iv.EnumerateArray())
				{
					string nm = e.TryGetProperty("item", out var n) ? (n.ValueKind == JsonValueKind.Number ? n.GetRawText() : n.GetString()) : "";
					int c = e.TryGetProperty("count", out var cv) && cv.ValueKind == JsonValueKind.Number ? cv.GetInt32() : 1;
					int t = Resolve(nm ?? "");
					if (t > 0 && c > 0) items.Add((t, c));
				}
			if (o.TryGetProperty("why", out var wv) && wv.ValueKind == JsonValueKind.String) why = wv.GetString();
			if (o.TryGetProperty("any_of", out var av) && av.ValueKind == JsonValueKind.True) anyOf = true;
		}
		catch (Exception e) { return Day2Http.Fail("bad_json", 400, e.Message); }
		if (items.Count == 0) return Day2Http.Fail("bad_params", 400, "POST /need {\"items\":[{\"item\":\"木材\",\"count\":40}]} 或 {\"text\":\"缺 木材x40、平台x100\"}");
		_lastSig = "";   // agent 主动要的不受 60 秒去重
		int pulls0 = _pulls;
		bool ok = HttpServerSystem.OnMain(() => Ask(items, why, anyOf), out string sent, timeoutMs: 2500);
		if (!ok) return Day2Http.Fail("game_busy", 503);
		string fromBag = _pulls != pulls0 ? LastBagPull : "";
		if (sent.Length == 0 && fromBag.Length == 0) return Day2Http.Fail("not_sent", 409, "单人游戏或清单是空的");
		return Day2Http.Ok(new { ok = true, from_void_bag = fromBag, asked = sent, any_of = anyOf, note = fromBag.Length > 0 ? "袋子里的正在取出,做完有 task_done task=void_bag" : "" });
	}
}

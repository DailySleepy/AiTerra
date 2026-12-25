using System.Collections.Generic;
using System.IO;
using System.Linq;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using Terraria;
using Terraria.GameContent;
using Terraria.ID;
using Terraria.ModLoader;
using Terraria.UI;
using Terraria.UI.Chat;

namespace AiTerra
{
	// 【实时伤害统计条】(11-13 主播:"实时的输出统计条放在这个位置,显示名字以及输出,可以展开看受到伤害以及拉仇恨时间")。
	// 只算打 boss(本体、毁灭者的节、机械骷髅王的手这类 realLife 指到 boss 的、Combat.BossPart):boss 出现时清零,打完留 90 秒。
	// 每个客户端算自己的(打出去 OnHitNPC/WithProj、挨打 OnHurt、boss.target 是我的帧数、奶了多少),联机每 30 帧经服务器发给队友(包 208)。
	// 画在右边装备栏和死亡计数下面、小地图上面;背包开着那里是时装染料,只在背包关着时画。
	// 12-08 主播:"加奶量和抗伤,还有 30 秒内的统计,可以切过去的那种" → 标题一行三个标签 伤害/奶量/抗伤 点了切,
	// 右边「全场 N秒 / 近30秒」点了切,最右 [+]/[-] 展开收起。/damage_meter {"view":"heal","window":"30s"} 同样能切
	public class DamageMeter : ModSystem
	{
		public const byte Pk = 208;
		public static bool Enabled = true;
		public static bool Expanded;
		public static int View;          // 0 伤害 1 奶量 2 抗伤
		public static bool Last30;       // true = 只看最近 30 秒
		static readonly string[] ViewNames = { "伤害", "奶量", "抗伤" };
		static readonly string[] ViewKeys = { "damage", "heal", "tank" };

		// 每人一行,数都放在 V 里(按下标),发包、30 秒窗口都整组处理,加新数只加一个下标
		public const int IDealt = 0, IMinion = 1, ITaken = 2, IAggro = 3, IHeal = 4, IHealOthers = 5, IOverheal = 6, IDeaths = 7, NV = 8;

		// 12-01 清单 25:Dealt 只算 boss 本体和部件;Minion 是同一场里打别的怪(克眼的仆从、史王的蓝史莱姆/尖刺史莱姆)的,分开列,
		// 免得"克对史王打了 1732、史王本体只掉 1035"这种误判。打死那一下溢出的伤害(overkill)也不算
		public sealed class Row
		{
			public string Name = "";
			public readonly long[] V = new long[NV];
			// 每 30 帧记一次累计值(只在 boss 战里记),近 30 秒 = 现在 - 30 秒前那一笔
			internal readonly List<(uint Tick, long[] V)> Hist = new();
			public long Dealt { get => V[IDealt]; set => V[IDealt] = value; }
			public long Minion { get => V[IMinion]; set => V[IMinion] = value; }
			public long Taken { get => V[ITaken]; set => V[ITaken] = value; }
			public int AggroTicks { get => (int)V[IAggro]; set => V[IAggro] = value; }
			public long Heal { get => V[IHeal]; set => V[IHeal] = value; }
			public long HealOthers { get => V[IHealOthers]; set => V[IHealOthers] = value; }
			public long Overheal { get => V[IOverheal]; set => V[IOverheal] = value; }
			public long Deaths { get => V[IDeaths]; set => V[IDeaths] = value; }
		}
		// 这场每个 boss 本体实际掉了多少血(按 boss 自己的 life 量,和谁打的无关),对账用
		sealed class BossHp { public string Name = ""; public int Type, LifeMax, Life; public bool Gone; }
		static readonly Dictionary<int, BossHp> _bossHp = new();
		static readonly Dictionary<int, Row> _rows = new();
		static bool _fight;
		static uint _start, _end;
		const int ShowAfterTicks = 90 * 60;
		const int WindowTicks = 30 * 60, SnapEvery = 30, HistKeep = WindowTicks / SnapEvery + 6;

		public static Row Mine(Player p)
		{
			if (!_rows.TryGetValue(p.whoAmI, out var r)) _rows[p.whoAmI] = r = new Row();
			r.Name = p.name;
			return r;
		}

		public static bool IsBossTarget(NPC n)
		{
			if (n == null || !n.active) return false;
			if (CountsAsBoss(n) || GolemPart(n.type)) return true;
			if (n.realLife >= 0 && n.realLife < Main.maxNPCs && CountsAsBoss(Main.npc[n.realLife])) return true;
			return Combat.BossPart(n.type);
		}

		// 【石巨人的头和拳头】(12-07 直播:打两分钟统计条和血量只看本体,本体掉 80、克的 dealt=0)。它们没有 boss 标志、也不在 ShouldBeCountedAsBoss 里,
		// 原版 AI_045 头(246)在场时本体每帧 dontTakeDamage=true,第一阶段所有伤害都打在头和拳头上。算 boss 部件:进 dealt、进 boss_hp。
		// 脱离后的头(GolemHeadFree 249)原版无敌,不算
		public static bool GolemPart(int type) => type is NPCID.GolemHead or NPCID.GolemFistLeft or NPCID.GolemFistRight;

		// 11-24 克文第 3 条:第四次世吞(蠕虫诱饵召的,214 秒打死)伤害统计一直没开:fight:false、seconds 停在上一场的 135、队友那几行不动。
		// 世吞的节不是 npc.boss(只在 ShouldBeCountedAsBoss 里),AnyBoss() 一直是 false:不清零、不每 30 帧同步给队友,
		// 只有自己的 Dealt 在涨(IsBossTarget 靠 BossPart 认得世吞)。这里把它们算 boss
		public static bool CountsAsBoss(NPC n) =>
			n != null && n.active && (n.boss || n.type >= 0 && n.type < NPCID.Sets.ShouldBeCountedAsBoss.Length && NPCID.Sets.ShouldBeCountedAsBoss[n.type]
				|| n.type is NPCID.EaterofWorldsHead or NPCID.EaterofWorldsBody or NPCID.EaterofWorldsTail);

		public static bool AnyBoss()
		{
			for (int i = 0; i < Main.maxNPCs; i++) if (CountsAsBoss(Main.npc[i])) return true;
			return false;
		}

		public static bool InFight => _fight;

		public override void Load() => On_Player.HealEffect += OnHealEffect;

		public override void PostUpdateEverything()
		{
			if (Main.dedServ) return;
			var p = Main.LocalPlayer;
			if (p == null || !p.active) return;
			bool boss = AnyBoss();
			if (boss && !_fight) { _rows.Clear(); _bossHp.Clear(); _start = Main.GameUpdateCount; DiagLog.Write("[meter] boss 出现,伤害统计清零"); }
			if (!boss && _fight)
			{
				_end = Main.GameUpdateCount;
				Snapshot(_end);
				// 终场立即补发一次最终统计,避免最后 ≤0.5 秒(30 帧同步间隔内)的斩杀伤害没同步给队友
				if (Main.netMode == NetmodeID.MultiplayerClient) Send(p);
			}
			_fight = boss;
			if (!boss) return;
			TrackBossHp();
			// 拉仇恨:有 boss 盯着我
			for (int i = 0; i < Main.maxNPCs; i++)
			{
				var n = Main.npc[i];
				if (CountsAsBoss(n) && n.target == p.whoAmI) { Mine(p).AggroTicks++; break; }
			}
			if (Main.netMode == NetmodeID.MultiplayerClient && Main.GameUpdateCount % 30 == 0) Send(p);
			if ((Main.GameUpdateCount - _start) % SnapEvery == 0) Snapshot(Main.GameUpdateCount);
		}

		static void Snapshot(uint tick)
		{
			foreach (var r in _rows.Values)
			{
				r.Hist.Add((tick, (long[])r.V.Clone()));
				if (r.Hist.Count > HistKeep) r.Hist.RemoveAt(0);
			}
		}

		// 这一行在"全场"或"近 30 秒"里的各项数,secs = 这段有几秒(这场不到 30 秒就是这场的秒数)
		static long[] Span(Row r, bool last30, uint now, out float secs)
		{
			if (!last30) { secs = System.Math.Max(1f, (now - _start) / 60f); return r.V; }
			// 30 秒前(含)最近的一笔;没有就是这场刚开始(全 0)
			long[] baseV = null; uint baseTick = _start;
			uint cutoff = now > WindowTicks ? now - WindowTicks : 0;
			for (int i = r.Hist.Count - 1; i >= 0; i--)
				if (r.Hist[i].Tick <= cutoff) { baseV = r.Hist[i].V; baseTick = r.Hist[i].Tick; break; }
			secs = System.Math.Max(1f, (now - System.Math.Max(baseTick, _start)) / 60f);
			var o = new long[NV];
			for (int k = 0; k < NV; k++) o[k] = System.Math.Max(0, r.V[k] - (baseV?[k] ?? 0));
			return o;
		}

		// boss 本体的血:每帧记一次。boss 走了/死了就停在最后一次看到的血量
		static void TrackBossHp()
		{
			foreach (var b in _bossHp.Values) b.Gone = true;
			for (int i = 0; i < Main.maxNPCs; i++)
			{
				var n = Main.npc[i];
				if (!CountsAsBoss(n) && !GolemPart(n.type) || n.realLife >= 0 && n.realLife != i) continue;   // 12-07 石巨人头/拳头各记一行   // 毁灭者这类共用血条的只记 realLife 指向的那节
				if (!_bossHp.TryGetValue(i, out var b) || b.Type != n.type) _bossHp[i] = b = new BossHp { Type = n.type, Name = n.TypeName };
				b.LifeMax = n.lifeMax; b.Life = n.life; b.Gone = false;
			}
		}

		// 打中的这只算 boss 本体/部件(→ Dealt),还是 boss 战期间顺手打的小怪(→ Minion)
		public static void NoteHit(Player p, NPC target, int damageDone)
		{
			if (p == null || p.whoAmI != Main.myPlayer || target == null) return;
			// 打死那一下溢出的伤害不算:OnHit 时 life 已经扣过了,负数就是溢出
			int dmg = damageDone + System.Math.Min(0, target.life);
			if (dmg <= 0) return;
			if (IsBossTarget(target)) Mine(p).Dealt += dmg;
			else if (_fight && !target.friendly && target.lifeMax > 5) Mine(p).Minion += dmg;
		}

		// ───────── 奶量 ─────────
		// 原版(tML 1.4.4.9 反编译)所有回血都会调 Player.HealEffect 冒绿字,按谁那头调来分:
		//   · 自己回自己(喝药 ApplyLifeAndOrMana、Player.Heal 吃心/模组回血、加血上限):在自己客户端,目标是自己,broadcast=true
		//   · 治疗弹/吸血弹(aiStyle 52:幽灵兜帽的 SpiritHeal、吸血鬼刀/幽灵套吸血的 VampireHeal):在**弹幕主人**的客户端,
		//     owner==myPlayer 时给 ai[0] 那个玩家 HealEffect(ai[1], broadcast:false) 再发包 66 → 记给弹幕主人,目标可以是队友
		//   · 收到包 66(被别人奶)、包 35(别人回血的绿字)也会调 HealEffect,那是别人那头已经记过的,这里不记
		//   · 护士(Main 里 player[myPlayer].HealEffect)是花钱买的,不算奶量
		// 只记有效治疗:目标这一帧开头缺多少血封顶,超出的算溢出(Overheal)。自然回血(lifeRegen)不走 HealEffect,不算
		internal static int HealCtxOwner = -1;
		static readonly int[] _lifeAtFrame = new int[Main.maxPlayers + 1], _healedThisFrame = new int[Main.maxPlayers + 1];

		public override void PreUpdatePlayers()
		{
			HealCtxOwner = -1;
			for (int i = 0; i < Main.maxPlayers; i++)
			{
				var pl = Main.player[i];
				_lifeAtFrame[i] = pl != null && pl.active ? pl.statLife : 0;
				_healedThisFrame[i] = 0;
			}
		}

		public override void PostUpdateProjectiles() => HealCtxOwner = -1;

		// 这一帧里血被扣了/被直接改了(挨打 PostHurt、/debug_hp):基准改成现在的血。
		// 实测:/debug_hp 把血压到 80,同一帧自动喝药回 150,按帧开头满血算成了全部溢出
		public static void ResetFrameLife(Player p)
		{
			if (p == null || p.whoAmI < 0 || p.whoAmI >= Main.maxPlayers) return;
			_lifeAtFrame[p.whoAmI] = p.statLife;
			_healedThisFrame[p.whoAmI] = 0;
		}

		static void OnHealEffect(On_Player.orig_HealEffect orig, Player self, int healAmount, bool broadcast)
		{
			orig(self, healAmount, broadcast);
			try { NoteHeal(self, healAmount, broadcast); } catch (System.Exception e) { DiagLog.Write("[meter] 记奶量出错 " + e.Message); }
		}

		static void NoteHeal(Player target, int amount, bool broadcast)
		{
			if (Main.dedServ || !_fight || amount <= 0 || target == null) return;
			int me = Main.myPlayer;
			bool fromMyProj = HealCtxOwner == me;
			bool selfHeal = !fromMyProj && target.whoAmI == me && broadcast && !TalkingToNurse();
			if (!fromMyProj && !selfHeal) return;
			int t = target.whoAmI;
			if (t < 0 || t >= Main.maxPlayers) return;
			int missing = System.Math.Max(0, target.statLifeMax2 - _lifeAtFrame[t] - _healedThisFrame[t]);
			int eff = System.Math.Min(amount, missing);
			_healedThisFrame[t] += eff;
			var r = Mine(Main.LocalPlayer);
			r.Heal += eff;
			r.Overheal += amount - eff;
			if (t != me) r.HealOthers += eff;
		}

		static bool TalkingToNurse()
		{
			int n = Main.LocalPlayer.talkNPC;
			return n >= 0 && n < Main.maxNPCs && Main.npc[n].active && Main.npc[n].type == NPCID.Nurse;
		}

		public static void NoteDeath(Player p)
		{
			if (p != null && p.whoAmI == Main.myPlayer && _fight) Mine(p).Deaths++;
		}

		// 包 208:谁 + 一组数(先写个数,收的一方按个数读,以后加数不用两头对齐下标)
		static void Send(Player p)
		{
			var r = Mine(p);
			var pk = ModContent.GetInstance<AiTerra>().GetPacket();
			pk.Write(Pk); pk.Write((byte)p.whoAmI); pk.Write((byte)NV);
			for (int k = 0; k < NV; k++) pk.Write(r.V[k]);
			pk.Send();
		}

		public static void Receive(BinaryReader rd, int sender)
		{
			byte who = rd.ReadByte();
			int n = rd.ReadByte();
			var v = new long[n];
			for (int k = 0; k < n; k++) v[k] = rd.ReadInt64();
			if (Main.netMode == NetmodeID.Server)
			{
				var pk = ModContent.GetInstance<AiTerra>().GetPacket();
				pk.Write(Pk); pk.Write((byte)sender); pk.Write((byte)n);
				for (int k = 0; k < n; k++) pk.Write(v[k]);
				pk.Send(-1, sender);
				return;
			}
			if (who >= Main.maxPlayers || who == Main.myPlayer || Main.player[who]?.active != true) return;
			if (!_rows.TryGetValue(who, out var r)) _rows[who] = r = new Row();
			r.Name = Main.player[who].name;
			for (int k = 0; k < System.Math.Min(n, NV); k++) r.V[k] = v[k];
		}

		public override void OnWorldUnload() { _rows.Clear(); _bossHp.Clear(); _fight = false; }

		// 接口切视图:"damage"/"伤害"/0、"heal"/"奶量"/1、"tank"/"抗伤"/2;窗口 "all"/"全场"、"30s"/"30秒"
		public static bool SetView(string v)
		{
			if (string.IsNullOrWhiteSpace(v)) return false;
			v = v.Trim().ToLowerInvariant();
			for (int i = 0; i < ViewKeys.Length; i++)
				if (v == ViewKeys[i] || v == ViewNames[i] || v == i.ToString() || i == 0 && (v == "dealt" || v == "dps") || i == 1 && (v == "healing" || v == "治疗") || i == 2 && (v == "taken" || v == "承受" || v == "坦"))
				{ View = i; return true; }
			return false;
		}

		public static bool SetWindow(string w)
		{
			if (string.IsNullOrWhiteSpace(w)) return false;
			w = w.Trim().ToLowerInvariant();
			if (w is "30" or "30s" or "30秒" or "近30秒" or "last30") { Last30 = true; return true; }
			if (w is "all" or "全场" or "fight" or "total") { Last30 = false; return true; }
			return false;
		}

		static int Pct(long val, long total) => total > 0 ? (int)System.Math.Round(val * 100.0 / total) : 0;

		static long TotalBossLost()
		{
			long sum = 0;
			foreach (var b in _bossHp.Values) sum += System.Math.Max(0, b.LifeMax - b.Life);
			return sum;
		}

		static List<Row> SummaryRows(out float secs)
		{
			uint now = _fight ? Main.GameUpdateCount : _end;
			if (now < _start) now = _start;
			secs = System.Math.Max(1f, (now - _start) / 60f);
			if (_rows.Count == 0) return null;
			var list = _rows
				.Where(kv => Main.player[kv.Key]?.active == true || kv.Key == Main.myPlayer || kv.Value.Dealt > 0 || kv.Value.Heal > 0 || kv.Value.Deaths > 0)
				.OrderByDescending(kv => kv.Value.Dealt)
				.Select(kv => kv.Value)
				.ToList();
			return list.Count > 0 ? list : null;
		}

		// 供 boss_fight_end 事件附带的轻量战后伤害摘要(只含复盘核心指标,不含 last30 和长 note)。无记录时返回 null
		public static string FightSummaryJson()
		{
			var list = SummaryRows(out float secs);
			if (list == null) return null;
			long totalDealt = list.Sum(r => r.Dealt);
			long bossLost = TotalBossLost();
			var players = list.Select(r =>
				"{\"name\":\"" + HttpServerSystem.JsonEscPublic(r.Name)
				+ "\",\"dealt\":" + r.Dealt
				+ ",\"pct\":" + Pct(r.Dealt, totalDealt)
				+ ",\"dps\":" + (int)(r.Dealt / secs)
				+ ",\"taken\":" + r.Taken
				+ ",\"heal\":" + r.Heal
				+ ",\"deaths\":" + r.Deaths + "}");
			return "{\"seconds\":" + (int)secs
				+ ",\"total_dealt\":" + totalDealt
				+ ",\"boss_lost\":" + bossLost
				+ ",\"players\":[" + string.Join(",", players) + "]}";
		}

		// 供 DiagLog(jump_trace.log)落盘的战后单行伤害核对摘要
		public static string FightSummaryLog()
		{
			var list = SummaryRows(out float secs);
			if (list == null) return "damage=none";
			long totalDealt = list.Sum(r => r.Dealt);
			long bossLost = TotalBossLost();
			var parts = list.Select(r => $"{r.Name}={r.Dealt}({Pct(r.Dealt, totalDealt)}%,{(int)(r.Dealt / secs)}/s,承{r.Taken},奶{r.Heal},死{r.Deaths})");
			return $"{(int)secs}秒 total={totalDealt} boss_lost={bossLost} | {string.Join(" ", parts)}";
		}

		public static string Json()
		{
			uint now = _fight ? Main.GameUpdateCount : _end;
			if (now < _start) now = _start;
			float secs = System.Math.Max(1f, (now - _start) / 60f);
			long totalDealt = _rows.Values.Sum(r => r.Dealt);
			long bossLost = TotalBossLost();
			var rows = _rows.OrderByDescending(kv => kv.Value.Dealt).Select(kv =>
			{
				var r = kv.Value;
				var w = Span(r, true, now, out float ws);
				return "{\"name\":\"" + HttpServerSystem.JsonEscPublic(r.Name) + "\",\"dealt\":" + r.Dealt + ",\"pct\":" + Pct(r.Dealt, totalDealt) + ",\"dps\":" + (int)(r.Dealt / secs)
					+ ",\"minion_dealt\":" + r.Minion
					+ ",\"taken\":" + r.Taken + ",\"dtps\":" + (int)(r.Taken / secs) + ",\"aggro_seconds\":" + (r.AggroTicks / 60) + ",\"deaths\":" + r.Deaths
					+ ",\"heal\":" + r.Heal + ",\"hps\":" + (int)(r.Heal / secs) + ",\"heal_to_others\":" + r.HealOthers + ",\"overheal\":" + r.Overheal
					+ ",\"last30\":{\"seconds\":" + (int)ws + ",\"dealt\":" + w[IDealt] + ",\"dps\":" + (int)(w[IDealt] / ws)
					+ ",\"heal\":" + w[IHeal] + ",\"hps\":" + (int)(w[IHeal] / ws) + ",\"taken\":" + w[ITaken] + ",\"dtps\":" + (int)(w[ITaken] / ws)
					+ ",\"aggro_seconds\":" + (w[IAggro] / 60) + ",\"deaths\":" + w[IDeaths] + "}}";
			});
			var bossHp = _bossHp.Values.Select(b => "{\"name\":\"" + HttpServerSystem.JsonEscPublic(b.Name) + "\",\"type\":" + b.Type + ",\"life\":" + b.Life
				+ ",\"life_max\":" + b.LifeMax + ",\"lost\":" + System.Math.Max(0, b.LifeMax - b.Life) + ",\"present\":" + (b.Gone ? "false" : "true") + "}");
			return "{\"ok\":true,\"on\":" + (Enabled ? "true" : "false") + ",\"expanded\":" + (Expanded ? "true" : "false")
				+ ",\"view\":\"" + ViewKeys[View] + "\",\"window\":\"" + (Last30 ? "30s" : "all") + "\",\"fight\":" + (_fight ? "true" : "false")
				+ ",\"seconds\":" + (int)secs + ",\"total_dealt\":" + totalDealt + ",\"boss_lost\":" + bossLost + ",\"rows\":[" + string.Join(",", rows) + "]"
				+ ",\"boss_hp\":[" + string.Join(",", bossHp) + "]"
				+ ",\"note\":\"dealt=打 boss 本体和部件(克眼本体、史王本体、骷髅王的手、世吞的节、石巨人的头和拳头)的伤害,minion_dealt=同一场打小怪(仆从、小史莱姆)的,不算进 dealt;"
				+ "boss_hp 是 boss 自己实际掉的血(lost),所有人的 dealt 加起来应该和 lost 差不多;heal=有效治疗(喝药、吸血、心、治疗弹奶队友,不含溢出和护士、自然回血),"
				+ "heal_to_others=其中奶给队友的;taken=boss 战里挨的打;last30=最近 30 秒(这场不到 30 秒就是整场)。"
				+ "画面上的统计条:点标题的 伤害/奶量/抗伤 切,点「全场/近30秒」切窗口;接口 {\\\"view\\\":\\\"heal\\\",\\\"window\\\":\\\"30s\\\"}\"}";
		}

		public override void ModifyInterfaceLayers(List<GameInterfaceLayer> layers)
		{
			int i = layers.FindIndex(l => l.Name == "Vanilla: Inventory");
			if (i < 0) return;
			layers.Insert(i + 1, new LegacyGameInterfaceLayer("AiTerra: Damage Meter", Draw, InterfaceScaleType.UI));
		}

		// 红盾死亡计数下面:EquipNearMap 的 SlotLayout.DefenseCenter() + 一行(死亡计数中心)+ 半个盾 + 间隙。
		// 1280×1440 窗口实测原来的估算值(90+7×56×0.85)压在红盾上(11-13)
		// 第一版按 DefenseCenter 自己算,界面缩放下 inventoryScale 跟画盾那会儿不一样,标题被红盾压住 → 改读 EquipNearMap 画完记下的底边
		static System.Reflection.FieldInfo _deathsBottom, _deathsTick;
		static bool _defLooked;
		static int TopY()
		{
			if (!_defLooked)
			{
				_defLooked = true;
				if (ModLoader.TryGetMod("EquipNearMap", out var m))
				{
					var t = m.Code?.GetType("EquipNearMap.HudMoves");
					_deathsBottom = t?.GetField("DeathsBottomY", System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.Public);
					_deathsTick = t?.GetField("DeathsDrawnTick", System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.Public);
				}
			}
			try
			{
				if (_deathsBottom?.GetValue(null) is float b && b > 0 && _deathsTick?.GetValue(null) is uint tk && Main.GameUpdateCount - tk < 10)
					return (int)b + 8;
			}
			catch { _deathsBottom = null; }
			return 90 + (int)(9 * 56 * 0.85f);
		}

		static string Num(long v) => v >= 100000 ? $"{v / 1000f:0}k" : v >= 10000 ? $"{v / 1000f:0.0}k" : v.ToString();

		// 画一段可点的字,点中返回 true(按下那一帧)
		static bool Button(SpriteBatch sb, string text, float x, float y, float scale, Color normal, Color active, bool isActive, out float width)
		{
			var font = FontAssets.MouseText.Value;
			width = font.MeasureString(text).X * scale;
			var rect = new Rectangle((int)x - 2, (int)y - 2, (int)width + 4, (int)(22 * scale / 0.8f));
			bool hover = rect.Contains(Main.mouseX, Main.mouseY);
			Color c = hover ? Color.Yellow : isActive ? active : normal;
			ChatManager.DrawColorCodedStringWithShadow(sb, font, text, new Vector2(x, y), c, 0f, Vector2.Zero, new Vector2(scale));
			if (hover && Main.mouseLeft && Main.mouseLeftRelease) { Main.mouseLeftRelease = false; return true; }
			return false;
		}

		static readonly Color[] MeBar = { new(70, 140, 230), new(60, 190, 100), new(200, 70, 70) };
		static readonly Color[] MateBar = { new(220, 120, 60), new(150, 200, 70), new(200, 130, 60) };
		static readonly int[] MainIdx = { IDealt, IHeal, ITaken };

		static bool Draw()
		{
			if (!Enabled || Main.gameMenu || Main.playerInventory || Main.mapFullscreen || _rows.Count == 0) return true;
			if (!_fight && Main.GameUpdateCount - _end > ShowAfterTicks) return true;
			uint now = _fight ? Main.GameUpdateCount : _end;
			int view = System.Math.Clamp(View, 0, 2), mi = MainIdx[view];
			var rows = _rows.Where(kv => Main.player[kv.Key]?.active == true || kv.Key == Main.myPlayer)
				.Select(kv => (who: kv.Key, r: kv.Value, v: Span(kv.Value, Last30, now, out float s), secs: s))
				.OrderByDescending(t => t.v[mi]).ToList();
			if (rows.Count == 0) return true;
			long total = System.Math.Max(1, rows.Sum(t => t.v[mi]));
			long top = System.Math.Max(1, rows[0].v[mi]);
			float fightSecs = System.Math.Max(1f, (now - _start) / 60f);

			var font = FontAssets.MouseText.Value;
			const int W = 250, Head = 24, Line = 22, Pad = 6;
			int lines = rows.Count * (Expanded ? 2 : 1);
			int h = Head + lines * Line + Pad;
			// 右边:装备栏 2x4 + 防御/死亡计数下面(顶 90 + 7 行×47.6 左右),小地图在右下 —— 竖着放在这两者中间
			int x = Main.screenWidth - W - 12, y = TopY();
			var sb = Main.spriteBatch;
			var bg = new Rectangle(x, y, W, h);
			sb.Draw(TextureAssets.MagicPixel.Value, bg, new Color(10, 12, 28) * 0.72f);
			if (bg.Contains(Main.mouseX, Main.mouseY)) Main.LocalPlayer.mouseInterface = true;

			// 标题:伤害 奶量 抗伤(点了切) …… 全场 N秒 / 近30秒(点了切) [+]/[-](展开收起)
			const float hs = 0.75f;
			float hx = x + Pad;
			for (int i = 0; i < ViewNames.Length; i++)
			{
				if (Button(sb, ViewNames[i], hx, y + 3, hs, new Color(150, 150, 160), Color.White, i == view, out float tw)) View = i;
				if (i == view) sb.Draw(TextureAssets.MagicPixel.Value, new Rectangle((int)hx, y + Head - 4, (int)tw, 2), MeBar[i]);
				hx += tw + 10;
			}
			string exp = Expanded ? "[-]" : "[+]";
			float ew = font.MeasureString(exp).X * hs;
			float ex = x + W - Pad - ew;
			if (Button(sb, exp, ex, y + 3, hs, Color.White, Color.White, false, out _)) Expanded = !Expanded;
			string win = Last30 ? "近30秒" : $"全场 {fightSecs:0}秒";
			float ww = font.MeasureString(win).X * hs;
			if (Button(sb, win, ex - 8 - ww, y + 3, hs, new Color(200, 200, 200), new Color(255, 220, 120), Last30, out _)) Last30 = !Last30;

			int yy = y + Head;
			foreach (var (who, r, v, secs) in rows)
			{
				long val = v[mi];
				// 进度条:按这一栏最多的那个人的比例
				float frac = val / (float)top;
				Color bar = who == Main.myPlayer ? MeBar[view] : MateBar[view];
				sb.Draw(TextureAssets.MagicPixel.Value, new Rectangle(x + 2, yy + 2, (int)((W - 4) * frac), Line - 4), bar * 0.75f);
				string left = r.Name;
				string right = $"{Num(val)} ({val / secs:0}/秒) {val * 100 / total}%";
				ChatManager.DrawColorCodedStringWithShadow(sb, font, left, new Vector2(x + Pad, yy + 3), Color.White, 0f, Vector2.Zero, new Vector2(0.75f));
				float rw = font.MeasureString(right).X * 0.75f;
				ChatManager.DrawColorCodedStringWithShadow(sb, font, right, new Vector2(x + W - Pad - rw, yy + 3), Color.White, 0f, Vector2.Zero, new Vector2(0.75f));
				yy += Line;
				if (Expanded)
				{
					string more = view switch
					{
						1 => $"  给队友 {Num(v[IHealOthers])}  自己 {Num(v[IHeal] - v[IHealOthers])}  溢出 {Num(v[IOverheal])}",
						2 => $"  仇恨 {v[IAggro] / 60f:0}秒  死亡 {v[IDeaths]}次  输出 {Num(v[IDealt])}",
						_ => $"  小怪 {Num(v[IMinion])}  承受 {Num(v[ITaken])}  仇恨 {v[IAggro] / 60f:0}秒",
					};
					ChatManager.DrawColorCodedStringWithShadow(sb, font, more, new Vector2(x + Pad, yy + 3), new Color(200, 200, 200), 0f, Vector2.Zero, new Vector2(0.7f));
					yy += Line;
				}
			}
			return true;
		}
	}

	// 治疗弹/吸血弹(aiStyle 52)跑 AI 时记下"这一下是谁奶的",HealEffect 里据此把奶量记给弹幕主人。每个弹幕 PreAI 都重置,不会串到别的弹幕
	public class DamageMeterHealProj : GlobalProjectile
	{
		public override bool PreAI(Projectile projectile)
		{
			DamageMeter.HealCtxOwner = projectile.aiStyle == 52 && projectile.owner == Main.myPlayer ? projectile.owner : -1;
			return true;
		}

		public override void PostAI(Projectile projectile) => DamageMeter.HealCtxOwner = -1;
	}

	// 本机打出去的、挨的打、死了几次
	public class DamageMeterPlayer : ModPlayer
	{
		// 【12-01 清单 25 真根因】tML 1.4.4 的 ModPlayer.OnHitNPC 对近战和弹幕命中都会调(PlayerLoader.OnHitAnything 那条路),
		// 弹幕命中再额外调一次 OnHitNPCWithProj。以前两边都记 → 法杖/弓/鞭子打的伤害全记两遍
		// (测试档单人克眼:dealt 7722,克眼实际掉血 3861,正好两倍)。只在这里记一次
		public override void OnHitNPC(NPC target, NPC.HitInfo hit, int damageDone)
		{
			DamageMeter.NoteHit(Player, target, damageDone);
			if (Player.whoAmI == Main.myPlayer) HuntMode.NoteHit(target);
		}

		public override void OnHurt(Player.HurtInfo info)
		{
			if (Player.whoAmI == Main.myPlayer && DamageMeter.AnyBoss()) DamageMeter.Mine(Player).Taken += info.Damage;
		}

		// 扣完血以后:同一帧里接着回血(自动喝药)时按扣完的血算缺口
		public override void PostHurt(Player.HurtInfo info) => DamageMeter.ResetFrameLife(Player);

		public override void Kill(double damage, int hitDirection, bool pvp, Terraria.DataStructures.PlayerDeathReason damageSource)
			=> DamageMeter.NoteDeath(Player);
	}
}

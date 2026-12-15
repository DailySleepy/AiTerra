using System.Collections.Generic;
using Terraria;
using AiTerra.Nav.Game;

namespace AiTerra
{
	// 【自动任务给 agent 的任务让导航】(11-18 联机第四天 bug,鱼报:loot_go / tb_stash 跑着被"导航被 #xxxx 顶掉",捡一半就停)。
	// 鱼的日志(1117_204614)里 7 次"导航被顶掉":6 次是 /hunt 狩猎(半秒一查附近有怪就发寻路),1 次是 agent 自己发的寻路。
	// 原因:狩猎/守护/站桩只看 RecedingNav.Active 判断"别人在寻路",loot_go、存箱这些直接走 NavRunner,看不见;
	// loot_go 两件之间等吸过来那 45 帧、存箱开箱那几秒,导航本来就是空的,更看不见。
	// 规矩(主播定的方向):
	//   - 自动任务(狩猎、守护、站桩……)每次要发寻路/传送前先问 AgentBusy():agent 主动发起的任务在跑,就不发、不停别人的导航,
	//     等它做完再接着;
	//   - agent 主动发起的新任务顶掉旧任务可以,但被顶掉的那一方结果里写清是被谁顶掉的(NavOwner())。
	public static class NavYield
	{
		// agent 主动发起、正在用(或马上要用)导航的任务;没有返回 null。
		// 任务表沿用 TaskWatcher(agent 发的活都在那张表里,推 task_done 的就是它),再补几个不在表里、自己会走路的
		public static string AgentBusy()
		{
			if (LootSweep.IsRunning) return "loot_go";
			if (HomeStash.IsRunning) return "home_stash";
			if (SkyClimb.IsRunning) return "sky_climb";
			if (SkySide.IsRunning) return "sky_side";
			if (BridgeBuilder.IsRunning) return "bridge";
			var t = TaskWatcher.Running();
			return t.Count > 0 ? string.Join(",", t) : null;
		}

		// 【agent 的长任务不能两个一起驱动寻路】(12-07 #4:挖生命果 harvest 和重铸 reforge 同时跑,harvest 往丛林拉、reforge 往哥布林拉,
		// 人被拖着来回跑;重铸 Walk 段只等"别人的寻路停了"就发自己的,两边轮流顶掉对方)。
		// 规矩:后发起的长任务赢 —— 开工前把表里别的(在跑的)先停掉,回包写 preempted 说停了谁。表里是会自己走远路的 agent 任务,
		// 同一组的(挖矿/开箱/砸珠子都是 harvest 那一套)不算互相顶
		static readonly (string name, System.Func<bool> busy, System.Action<string> stop)[] LongNav =
		{
			("harvest", () => Harvest.IsRunning || MineMulti.Active || OrbBomb.IsRunning, why => { MineMulti.Stop(why); OrbBomb.Stop(why); Harvest.Stop(why); }),
			("reforge", () => ReforgeJob.IsRunning, why => ReforgeJob.Stop(why)),
			("shimmer_reroll", () => ShimmerReroll.IsRunning, why => ShimmerReroll.Stop(why)),
			("sell", () => SellJob.IsRunning, why => SellJob.Stop(why)),
			("home_stash", () => HomeStash.IsRunning, why => HomeStash.Stop(why)),
			("stash", () => Stash.IsRunning && !HomeStash.IsRunning, why => Stash.Stop(why)),
			("loot_go", () => LootSweep.IsRunning, why => LootSweep.Stop(why)),
			("cactus", () => CactusJob.IsRunning, why => CactusJob.Stop(why)),
			("pumpkin", () => PumpkinFarm.IsRunning, why => PumpkinFarm.Stop(why)),
		};

		// me 要开工:把别的长任务停掉,返回停了谁(逗号分开);没有返回 null。主线程调
		public static string Preempt(string me)
		{
			List<string> stopped = null;
			foreach (var (name, busy, stop) in LongNav)
			{
				if (name == me) continue;
				bool running;
				try { running = busy(); } catch { running = false; }
				if (!running) continue;
				try { stop($"被 {me} 顶掉(agent 新发的长任务,后发的优先)"); } catch (System.Exception e) { DiagLog.Write($"[navyield] 停 {name} 出错:{e.Message}"); }
				(stopped ??= new List<string>()).Add(name);
			}
			if (stopped == null) return null;
			// 有的 Stop 只收工不停寻路(Harvest 的 Finish),它发的那趟还会接着走:一起停(新任务还没发自己的寻路,调用方保证)
			if (RecedingNav.Active) RecedingNav.Stop();
			string list = string.Join(",", stopped);
			DiagLog.Write($"[navyield] {me} 开工:先停掉 {list}(两个长任务不能同时驱动寻路)");
			return list;
		}

		// 回包尾巴:,"preempted":"harvest","preempted_note":"..."
		public static string PreemptJson(string stopped, string me) => string.IsNullOrEmpty(stopped) ? ""
			: ",\"preempted\":\"" + HttpServerSystem.JsonEscPublic(stopped) + "\",\"preempted_note\":\"" + HttpServerSystem.JsonEscPublic($"{me} 开工前停掉了 {stopped}(两个长任务会抢寻路,后发的优先);要接着做先等 {me} 完") + "\"";

		// 现在导航是谁在用(给被顶掉的任务写进结果)。exclude = 自己的任务名(列表里别把自己算进去)
		public static string NavOwner(string exclude = null)
		{
			if (HuntMode.OwnsNav) return "狩猎 /hunt(自动)";
			if (Guard.OwnsNav) return "守护 /guard(自动)";
			if (Farm.OwnsNav) return "站桩/巡逻 /farm(自动)";
			if (FightLoot.Active) return "打完特殊怪捡掉落(自动)";
			var tasks = new List<string>(TaskWatcher.Running());
			if (exclude != null) tasks.Remove(exclude);
			if (HomeStash.IsRunning && exclude != "home_stash") tasks.Add("home_stash");
			if (SkyClimb.IsRunning && exclude != "sky_climb") tasks.Add("sky_climb");
			string who = tasks.Count > 0 ? string.Join(",", tasks) : "";
			if (RecedingNav.Active)
				return (who.Length > 0 ? who + " 的" : "agent 的 tb_nav 或别的模块的") + $"寻路(去 ({RecedingNav.RequestedWx},{RecedingNav.RequestedWy}))";
			if (who.Length > 0) return who;
			return NavRunner.IsActive ? "别的模块直接发的导航(自动拾取/直通车/走位……)" : "不明";
		}
	}
}

using System;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.IO;
using System.Linq;
using System.Text;

namespace AiTerra
{
	// 按需单接口规格卡：GET /help?op=<name>（也支持 POST /help {"op":"..."}）
	// 优先命中内置高频复杂接口规格卡，其次从 CAPABILITIES.md 切片兜底，保持低维护成本与单一真相源。
	internal static class HelpHttp
	{
		internal static bool Handles(string path) => path == "/help";

		static readonly Dictionary<string, string> Cards = new(StringComparer.OrdinalIgnoreCase)
		{
			["give"] = "POST /give — 当面把背包物品交给队友。\n"
				+ "参数: item(必填,兼容 name/item_name,支持中英文名/数字ID) | count(兼容 qty/amount,0=全部) | to(兼容 who,队友名,不填优先选最近AI队友) | slot(可选,精确指定背包格0~57;不填优先交无前缀/非收藏格) | keep_favorited(bool) | force(bool,允许交出收藏格) | allow_duplicate(bool,跳过重复补给护栏)。\n"
				+ "防呆: 传入未识别字段直接 400 拒绝,绝不静默兜底;命中队友已认领或刚满足的补给单会 409 duplicate_supply 拦下(传 allow_duplicate:true 放行)。连发会排队,每单结束推 task_done(task=give)。\n"
				+ "示例: {\"item\":\"木材\",\"count\":50,\"to\":\"ChonkyWhale\"} 或 {\"slot\":12,\"to\":\"HydroNeko\"}。取消队列: /give_stop。",

			["stash_take"] = "POST /stash_take — 从附近箱子取出指定物品。\n"
				+ "参数: name(必填,兼容 item/id/item_id) | count(兼容 qty/amount,0=全部) | radius(默认80)。\n"
				+ "防呆: 未识别字段直接 400 拒绝,避免 qty 误写导致全部取出。结束推 task_done(task=stash),详情查 /stash_status。\n"
				+ "示例: {\"item\":\"铁锭\",\"count\":20,\"radius\":100}。",

			["stash"] = "POST /stash — 把用不上的物品存入附近箱子(建议优先用 tb_stash 回家存)。\n"
				+ "参数: keep(留身上,支持逗号串或字符串数组) | only(只存这些,支持逗号串或数组) | all(bool,热键栏外全存) | sell(bool,默认true先卖) | radius(默认80)。\n"
				+ "示例: {\"keep\":[\"铁锭\",\"凝胶\"],\"radius\":80}。",

			["combat"] = "POST /combat — 自动战斗与走位总开关。\n"
				+ "参数: on(true/false,必须显式传才会修改开关) | minions(bool) | sentries(bool) | view_cap(auto/on/off)。\n"
				+ "防呆: 传 {} 仅查看当前状态,不会翻转开关。\n"
				+ "示例: {} 查看; {\"on\":true} 开启战斗; {\"minions\":false} 仅关召唤物。",

			["manual"] = "POST /manual — 人工控制模式开关(开启时自动战斗与躲避不接管)。\n"
				+ "参数: on(true/false)。传 {} 仅查看当前状态,必须显式传 on 才修改。\n"
				+ "示例: {} 查看; {\"on\":false} 恢复自动。",

			["fight"] = "POST /fight — 开启或停止自动战斗。\n"
				+ "参数: active(兼容 on,true/false) | max_dist(默认20)。不传 on/active 时保持原有开启语义,传 {\"on\":false} 或 {\"active\":false} 停止。",

			["drop"] = "POST /drop (或 /drop_item) — 丢弃背包物品(传 {} 为从脚下平台穿下)。\n"
				+ "单件: {\"item\":\"名字或id\",\"count\":N} 或 {\"slot\":格号,\"count\":N}。\n"
				+ "批量: {\"items\":[\"泥块\",{\"item\":\"木箭\",\"count\":50}]} 或 {\"slots\":[12,13,14]}。\n"
				+ "保护开关: allow_building(true=允许丢土块/石块) | allow_favorited(true=允许丢收藏格) | allow_core(true=允许丢核心常驻物:魔镜/虚空袋/钱币槽/药水袋/最好工具/唯一坐骑钩爪) | near_shimmer(bool) | cursor(true=清鼠标物品)。",

			["open_bags"] = "POST /open_bags — 开宝藏袋/钓鱼匣子。\n"
				+ "参数: what(boss/crates/all,传了即默认 op=open) | op(list/open/stop,传 {} 仅查看并返回各袋子所需空格与缺口) | count(最多开几个)。\n"
				+ "示例: {} 查看袋子与空格缺口; {\"what\":\"boss\"} 开全部宝藏袋。",

			["reforge"] = "POST /reforge — 找哥布林工匠重铸到目标前缀。\n"
				+ "参数: item(或 slot) | target(如\"虚幻\"/\"top2\",不给默认最高档) | accept(次选前缀,字符串如\"致命|恶魔\"或数组) | budget_gold(默认100即1铂)/budget(铜币) | max_tries(默认30) | force(true=无视微光重铸拦截强行花钱重铸) | quote(true=仅报价)。\n"
				+ "示例: {\"item\":\"凤凰爆破枪\",\"target\":\"虚幻\",\"accept\":[\"致命\",\"恶魔\"],\"budget_gold\":200,\"force\":true}。",

			["unequip"] = "POST /unequip — 把穿戴装备脱回背包。\n"
				+ "参数: item(名字或id) | armor_slot(兼容 slot,0~2护甲,3~9饰品,10~19时装) | what(armor/accessories/vanity/all)。\n"
				+ "示例: {\"slot\":3} 或 {\"item\":\"赫尔墨斯靴\"}。",

			["pylon_go"] = "POST /pylon_go — 通过晶塔传送。\n"
				+ "参数: to(兼容 name,晶塔名如\"丛林\"/\"森林\") 或目标坐标 gx,gy(兼容 x,y)。\n"
				+ "示例: {\"to\":\"丛林\"} 或 {\"x\":1200,\"y\":400}。",

			["nav_recede"] = "POST /nav_recede — 滚动视界导航(底层,一般推荐直接用 tb_nav)。\n"
				+ "参数: gx,gy(兼容 x,y) | no_dig(bool) | stand/reach/exact/snap(bool)。结束推 nav_done。",

			["nav2/go"] = "POST /nav2/go — 新导航引擎直达。\n"
				+ "参数: gx,gy(兼容 x,y)。查进度: GET /nav2/status;取消: POST /nav2/cancel。",

			["find_chests"] = "POST /find_chests — 按种类或物品找宝箱。\n"
				+ "参数: kind/kinds(如 ivy/gold/dungeon/shadow/ice) | item/name | cx,cy(兼容 x,y,参考中心点) | n(默认10) | max_dist | unopened(bool) | opened(bool) | go(true直接去取)。\n"
				+ "防呆: 不认识的坐标/过滤键会 400 拒绝。",

			["arena_build"] = "POST /arena_build — 建 Boss 战斗平台。\n"
				+ "参数: x,y(或 gx,gy,默认脚下) | width | layers | solid_base(bool,默认true;水面/悬空无锚点时设 false 或先 /bridge 搭垫脚) | name | pause/resume。\n"
				+ "常见报错: rejected_no_anchor → 传 solid_base:false 或先 /bridge; out_of_world → 坐标需在安全世界边界内。",

			["plantera_lure"] = "POST /plantera_lure — 挖世纪之花花苞并引回场地。\n"
				+ "参数: site(场地名) | bulb([x,y] 或 \"arena\",不给自动挑场地外最近花苞) | seconds(默认600) | recall(bool) | chase(格数)。\n"
				+ "报错 not_bulb 时会返回该格实际物块名与最近花苞坐标。",

			["tile_use"] = "POST /tile_use — 走近并右键指定图格(神庙祭坛/床/门/拉杆等)。\n"
				+ "参数: x,y(兼容 gx,gy) | seconds(默认60)。完成后回包与 /tile_use_status 会附带消耗物及目标格属性变化摘要。",

			["shop_open"] = "POST /shop_open (或 /open_shop) — 打开城镇 NPC 商店。\n"
				+ "参数: name(兼容 npc/npc_name,如\"商人\") | who(兼容 npc_id,实例下标) | type(兼容 npc_type,类型号)。\n"
				+ "失败会区分距离过远(out_of_reach)、角色死亡、或该 NPC/模组 NPC 未注册标准商店。",

			["shop_buy"] = "POST /shop_buy (或 /buy) — 向当前已打开的商店购买物品。\n"
				+ "参数: item(兼容 item_id/type/id/name,支持中英文名/ID) | amount(兼容 count/qty,默认1) | force(bool,忽略背包空间警告)。",

			["halt"] = "POST /halt — 急停动作并切人工模式。\n"
				+ "参数: all(bool,true=同时取消排队的 /give 并关闭 /hunt)。默认会返回已停清单与仍在运行的未受管辖任务提示。",

			["events"] = "GET /events — 事件长轮询。\n"
				+ "参数: since(游标,不给返回最近20条) | timeout_ms(最大30000) | types(逗号分隔) | limit(默认100)。\n"
				+ "常用类型: task_done, nav_done, boss_spawned, boss_defeated, boss_gone, boss_fight_end, boss_loot_dropped, boss_bag, died, respawned, player_chat, hp_low, hazard, inventory_full, teammate_bag_full, trade_dropped, bound_npc_seen, dusk_soon, dawn, idle, afk。",

			["catch_bait"] = "POST /catch_bait — 抓鱼饵或指定小动物。\n"
				+ "参数: count(默认10) | radius(默认60) | seconds(默认120,巡逻默认420) | only(\"松露虫\"/\"七彩草蛉\"/英文名/NPC ID) | patrol(true/半径数字/[[x,y],...]自定义路径点)。",

			["have"] = "POST /have — 查询物品持有数量(背包/虚空袋/宠物/箱子/地上)。\n"
				+ "参数: item(兼容 name/id/item_id) | n(检查是否≥n,默认1)。",

			["use_item"] = "POST /use_item — 使用背包/虚空袋/药水袋中的物品并确认结果。\n"
				+ "参数: item(兼容 name/id) 或 slot(0~57); 对着格子用可加 target_wx,target_wy。",

			["craft"] = "POST /craft — 合成物品。\n"
				+ "参数: item_name(兼容 item/name/item_id/id) | amount(兼容 count/qty,默认1) | force(bool)。",
		};

		static readonly Dictionary<string, string> Aliases = new(StringComparer.OrdinalIgnoreCase)
		{
			["buy"] = "shop_buy",
			["open_shop"] = "shop_open",
			["drop_item"] = "drop",
			["find_chest"] = "find_chests",
			["nav"] = "nav_recede",
			["nav2"] = "nav2/go",
			["tb_wait"] = "events",
			["wait"] = "events",
			["tb_give"] = "give",
			["tb_stash_take"] = "stash_take",
			["tb_stash"] = "stash",
			["tb_buy"] = "shop_buy",
			["tb_halt"] = "halt",
			["tb_catch_bait"] = "catch_bait",
			["tb_nav"] = "nav_recede",
			["tb_craft"] = "craft",
		};

		internal static (int Status, string Body) Dispatch(string path, string payload, NameValueCollection query, string capabilitiesPath = null)
		{
			string op = query?["op"] ?? query?["name"] ?? "";
			if (string.IsNullOrWhiteSpace(op) && JsonReq.TryParse(payload, out var req, out _))
				op = req.Str("op", "name", "route", "path") ?? "";
			op = (op ?? "").Trim().TrimStart('/');

			if (op.Length == 0)
			{
				var list = Cards.Keys.OrderBy(k => k, StringComparer.Ordinal).ToArray();
				string idx = string.Join(", ", list);
				return (200, "{\"ok\":true,\"usage\":\"GET /help?op=<接口名> (如 /help?op=give)\",\"ops\":["
					+ string.Join(",", list.Select(k => "\"" + Esc(k) + "\""))
					+ "],\"hint\":\"常用事件见 GET /help?op=events;共内置 " + list.Length + " 张高频接口规格卡,其余接口按 CAPABILITIES.md 检索\"}");
			}

			string canonical = Aliases.TryGetValue(op, out var mapped) ? mapped : op;
			if (Cards.TryGetValue(canonical, out var card))
			{
				return (200, "{\"ok\":true,\"op\":\"" + Esc(canonical) + "\",\"source\":\"builtin\",\"spec\":\"" + Esc(card) + "\"}");
			}

			string mdHit = LookupInCapabilities(canonical, capabilitiesPath);
			if (!string.IsNullOrEmpty(mdHit))
			{
				return (200, "{\"ok\":true,\"op\":\"" + Esc(canonical) + "\",\"source\":\"capabilities\",\"spec\":\"" + Esc(mdHit) + "\"}");
			}

			var similar = Cards.Keys.Where(k => k.Contains(op, StringComparison.OrdinalIgnoreCase) || op.Contains(k, StringComparison.OrdinalIgnoreCase)).Take(8).ToArray();
			return (404, "{\"ok\":false,\"error\":\"help_not_found\",\"op\":\"" + Esc(op) + "\",\"similar\":["
				+ string.Join(",", similar.Select(k => "\"" + Esc(k) + "\""))
				+ "],\"hint\":\"调用 GET /help 查看全部高频接口列表\"}");
		}

		internal static string LookupInCapabilities(string op, string explicitPath = null)
		{
			try
			{
				string file = ResolveCapabilitiesPath(explicitPath);
				if (string.IsNullOrEmpty(file) || !File.Exists(file)) return null;
				string needle = "/" + op.TrimStart('/');
				var lines = File.ReadAllLines(file);
				var hits = new List<string>();
				foreach (string line in lines)
				{
					if (line.Contains(needle + "`", StringComparison.OrdinalIgnoreCase)
						|| line.Contains(needle + " ", StringComparison.OrdinalIgnoreCase)
						|| line.Contains(needle + "?", StringComparison.OrdinalIgnoreCase))
					{
						hits.Add(line.Trim());
						if (hits.Count >= 4) break;
					}
				}
				return hits.Count == 0 ? null : string.Join("\n", hits);
			}
			catch { return null; }
		}

		static string ResolveCapabilitiesPath(string explicitPath)
		{
			if (!string.IsNullOrEmpty(explicitPath)) return explicitPath;
			string[] candidates =
			{
				Path.Combine(Directory.GetCurrentDirectory(), "CAPABILITIES.md"),
				Path.Combine(AppContext.BaseDirectory, "CAPABILITIES.md"),
			};
			foreach (var c in candidates)
				if (File.Exists(c)) return c;
			return null;
		}

		static string Esc(string s)
		{
			if (string.IsNullOrEmpty(s)) return "";
			var sb = new StringBuilder(s.Length + 8);
			foreach (char c in s)
			{
				switch (c)
				{
					case '\\': sb.Append("\\\\"); break;
					case '"': sb.Append("\\\""); break;
					case '\n': sb.Append("\\n"); break;
					case '\r': sb.Append("\\r"); break;
					case '\t': sb.Append("\\t"); break;
					default: sb.Append(c); break;
				}
			}
			return sb.ToString();
		}
	}
}

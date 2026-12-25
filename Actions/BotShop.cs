using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.Xna.Framework;
using Terraria;
using Terraria.DataStructures;
using Terraria.ModLoader;

public static class BotShop
{
    public readonly record struct SettleResult(int Moved, int Remaining, string Why);
    public readonly record struct BuyResult(int Bought, int Stored, int Unsettled, string Why);
    public readonly record struct ShopEntry(string FullName, string Name);

    // 枚举指定 NPC 类型在 NPCShopDatabase 中注册的全部商店
    public static List<ShopEntry> GetRegisteredShops(int npcType)
    {
        var list = new List<ShopEntry>();
        foreach (var shop in NPCShopDatabase.AllShops)
        {
            if (shop != null && shop.NpcType == npcType)
                list.Add(new ShopEntry(shop.FullName, shop.Name));
        }
        return list;
    }

    // 解析目标商店全名：显式指定时按全名/标准拼接名/短名忽略大小写匹配；未指定时优先 "Shop"，否则回退到首个已注册商店
    static string ResolveShopName(int npcType, string shopName, List<ShopEntry> shops)
    {
        if (!string.IsNullOrWhiteSpace(shopName))
        {
            string q = shopName.Trim();
            if (NPCShopDatabase.TryGetNPCShop(q, out var exact) && exact.NpcType == npcType)
                return exact.FullName;

            string candidate = NPCShopDatabase.GetShopName(npcType, q);
            if (NPCShopDatabase.TryGetNPCShop(candidate, out var byFull) && byFull.NpcType == npcType)
                return byFull.FullName;

            foreach (var s in shops)
            {
                if (s.Name.Equals(q, StringComparison.OrdinalIgnoreCase)
                    || s.FullName.Equals(q, StringComparison.OrdinalIgnoreCase))
                    return s.FullName;
            }
            return null;
        }

        string defaultName = NPCShopDatabase.GetShopName(npcType, "Shop");
        if (NPCShopDatabase.TryGetNPCShop(defaultName, out _))
            return defaultName;

        return shops.Count > 0 ? shops[0].FullName : null;
    }

    // 安全读取模组 NPC 的对话按钮名，用于无标准商店时的诊断提示
    static string TryGetChatButtons(NPC npc)
    {
        try
        {
            string first = "", second = "";
            if (npc.ModNPC != null)
                npc.ModNPC.SetChatButtons(ref first, ref second);
            else if (Main.LocalPlayer?.talkNPC == npc.whoAmI)
                NPCLoader.SetChatButtons(ref first, ref second);

            var btns = new List<string>(2);
            if (!string.IsNullOrWhiteSpace(first)) btns.Add(first.Trim());
            if (!string.IsNullOrWhiteSpace(second)) btns.Add(second.Trim());
            return string.Join(" / ", btns);
        }
        catch
        {
            return "";
        }
    }

    // Matches the rectangle used by Player.Update to keep NPC chat open.
    public static bool InTalkRange(Player player, NPC npc)
    {
        int rx = Player.tileRangeX * 16, ry = Player.tileRangeY * 16;
        var range = new Rectangle(
            (int)(player.position.X + player.width / 2 - rx),
            (int)(player.position.Y + player.height / 2 - ry),
            rx * 2, ry * 2);
        return range.Intersects(npc.Hitbox);
    }

    // A snapshot only: NPC movement or another UI action can invalidate it later.
    public static string Why = "";
    public static bool IsOpen(int expectedNpcWho = -1)
    {
        Why = "";
        if (Main.gameMenu) { Why = "game_menu"; return false; }
        if (Main.dedServ) { Why = "server"; return false; }
        if (Main.instance == null) { Why = "no_instance"; return false; }
        if (!Main.playerInventory) { Why = "inventory_closed"; return false; }
        if (Main.npcShop <= 0) { Why = "npc_shop_index_" + Main.npcShop; return false; }
        if (Main.npcShop >= Main.instance.shop.Length) { Why = "shop_index_oob"; return false; }
        if (Main.instance.shop[Main.npcShop] == null) { Why = "shop_null"; return false; }

        Player p = Main.LocalPlayer;
        if (!p.active) { Why = "player_inactive"; return false; }
        if (p.dead) { Why = "player_dead"; return false; }
        if (p.chest != -1) { Why = "chest_open"; return false; }
        if (p.tileEntityAnchor.InUse) { Why = "anchor_in_use"; return false; }
        if ((uint)p.talkNPC >= (uint)Main.maxNPCs) { Why = "talk_npc_" + p.talkNPC; return false; }
        if (expectedNpcWho >= 0 && p.talkNPC != expectedNpcWho) { Why = "wrong_npc_" + p.talkNPC; return false; }

        NPC npc = Main.npc[p.talkNPC];
        if (!npc.active) { Why = "npc_inactive"; return false; }
        if (!InTalkRange(p, npc)) { Why = "out_of_range"; return false; }
        return true;
    }

    // Run on the game thread. npcWho is Main.npc's index, not an NPC type.
    // shopName 为空时优先打开 "Shop"，不存在则自动回退到该 NPC 在 NPCShopDatabase 注册的首个商店。
    public static bool Open(int npcWho, string shopName = null)
    {
        Why = "";
        if (Main.gameMenu) { Why = "game_menu"; return false; }
        if (Main.dedServ) { Why = "server"; return false; }
        if ((uint)npcWho >= (uint)Main.maxNPCs) { Why = "invalid_npc_index"; return false; }

        Player p = Main.LocalPlayer;
        NPC npc = Main.npc[npcWho];
        if (!p.active) { Why = "player_inactive"; return false; }
        if (p.dead) { Why = "player_dead"; return false; }
        if (!npc.active) { Why = "npc_inactive"; return false; }
        if (!InTalkRange(p, npc)) { Why = "out_of_range"; return false; }

        var shops = GetRegisteredShops(npc.type);
        string fullName = ResolveShopName(npc.type, shopName, shops);
        if (fullName == null)
        {
            if (shops.Count > 0 && !string.IsNullOrWhiteSpace(shopName))
            {
                string avail = string.Join(", ", shops.Select(s => s.Name));
                Why = $"shop_not_found({npc.FullName} 没有名为 {shopName.Trim()} 的商店，可用商店: {avail})";
            }
            else if (npc.ModNPC != null)
            {
                string buttons = TryGetChatButtons(npc);
                string btnInfo = buttons.Length > 0 ? $"，对话按钮: {buttons}" : "";
                Why = $"mod_npc_custom_shop({npc.FullName} 是模组NPC且未注册标准NPCShopDatabase商店,无法通过 /shop_open 直接打开{btnInfo})";
            }
            else
            {
                Why = $"no_shop({npc.FullName} 没有商店功能)";
            }
            return false;
        }

        Main.CancelHairWindow();
        Main.InGuideCraftMenu = Main.InReforgeMenu = false;
        p.chest = -1;
        p.sign = -1;
        p.tileEntityAnchor.Clear();
        p.SetTalkNPC(npcWho); // Also computes currentShoppingSettings.
        if (Main.netMode == Terraria.ID.NetmodeID.MultiplayerClient) NetMessage.SendData(Terraria.ID.MessageID.SyncTalkNPC, number:p.whoAmI);
        Main.npcChatText = "";
        Main.npcChatCornerItem = 0;
        AiTerra.InventoryUi.Open();
        Main.recBigList = false;
        Main.stackSplit = 9999;
        Main.SetNPCShopIndex(1);
        Main.instance.shop[1].SetupShop(fullName, npc);
        return IsOpen(npcWho);
    }

    // One normal-click purchase, delivered to the cursor like vanilla.
    public static bool BuyOne(int itemType) => BuyOne(itemType, out _);

    public static bool BuyOne(int itemType, out string why)
    {
        why = "shop_closed_or_out_of_range";
        if (!IsOpen())
            return false;

        Player p = Main.LocalPlayer;
        NPC npc = p.TalkNPC;
        Item[] shop = Main.instance.shop[Main.npcShop].item;
        Item offer = Array.Find(shop, i => i != null && !i.IsAir && i.type == itemType);
        why = "item_not_sold";
        if (offer == null)
            return false;
        why = "buy_hook_rejected";
        if (!PlayerLoader.CanBuyItem(p, npc, shop, offer))
            return false;

        Item mouse = Main.mouseItem;
        why = "cursor_incompatible_or_full";
        if (!mouse.IsAir && (mouse.type != offer.type || mouse.netID != offer.netID ||
            !ItemLoader.CanStack(mouse, offer) || mouse.stack >= mouse.maxStack))
            return false;

        p.GetItemExpectedPrice(offer, out _, out long price);
        bool payCoins = offer.shopSpecialCurrency == -1;
        why = "payment_failed";
        if (!p.BuyItem(price, offer.shopSpecialCurrency))
            return false;

        Item bought = offer.Clone();
        bought.stack = 1;
        bought.buyOnce = bought.isAShopItem = false;
        if (bought.shopSpecialCurrency != -1) {
            bought.shopSpecialCurrency = -1;
            bought.shopCustomPrice = null;
        }
        bought.OnCreated(new BuyItemCreationContext(mouse, npc));
        if (mouse.IsAir)
            Main.mouseItem = bought;
        else
            ItemLoader.StackItems(mouse, offer, out _, infiniteSource: true, numToTransfer: 1);

        if (!offer.buyOnce)
            Main.shopSellbackHelper.Add(offer);
        else if (--offer.stack <= 0)
            offer.TurnToAir();

        PlayerLoader.PostBuyItem(p, npc, shop, Main.mouseItem);
        // 头顶显示(11-18 主播):连买几个合成一行,带合计花了多少
        AiTerra.ActionTags.Count("购买", bought.type, 1, bought.Name);
        if (payCoins) AiTerra.ActionTags.Money("花", price);
        why = "bought";
        return true;
    }

    // Explicitly settles WHATEVER is currently held, even if no shop is open.
    // Call this as one uninterrupted action on the game thread.
    public static SettleResult Settle()
    {
        int before = Main.mouseItem.IsAir ? 0 : Main.mouseItem.stack;
        if (Main.gameMenu || Main.dedServ)
            return new SettleResult(0, before, "not_in_game");

        Player p = Main.LocalPlayer;
        if (!p.active || p.dead)
            return new SettleResult(0, before, "player_unavailable");

        if (before == 0)
            return new SettleResult(0, 0, "settled");

        // GetItem can store the actual input instance in the inventory.
        // Do NOT TurnToAir() the old mouse item after this call.
        Main.mouseItem = p.GetItem(p.whoAmI, Main.mouseItem,
            GetItemSettings.InventoryEntityToPlayerInventorySettings);
        p.inventory[58] = Main.mouseItem.Clone(); // Vanilla's cursor mirror is a clone.

        int remaining = Main.mouseItem.IsAir ? 0 : Main.mouseItem.stack;
        if (remaining > 0)
            Main.playerInventory = true; // Avoid a closed-inventory drop on the next update.
        return new SettleResult(before - remaining, remaining,
            remaining == 0 ? "settled" : "bag_remainder");
    }

    // Agent endpoint: pass toBag:true by default in the HTTP handler.
    // The existing two-argument Buy below keeps its original cursor behavior.
    public static BuyResult Buy(int itemType, int count, bool toBag)
    {
        if (count <= 0)
            return new BuyResult(0, 0, 0, "invalid_count");
        if (!IsOpen())
            return new BuyResult(0, 0, 0, "shop_closed_or_out_of_range");
        if (toBag && !Main.mouseItem.IsAir)
            return new BuyResult(0, 0, 0, "cursor_occupied");

        int bought = 0, stored = 0, unsettled = 0;
        string why = "bought";
        while (bought < count) {
            if (!BuyOne(itemType, out why))
                break;

            bought++;
            if (!toBag) {
                unsettled++;
                continue;
            }

            SettleResult result = Settle();
            stored += result.Moved;
            unsettled = result.Remaining;
            if (unsettled > 0 || result.Why != "settled") {
                why = result.Why;
                break;
            }
        }

        return new BuyResult(bought, stored, unsettled, why);
    }

    // Route agent-controlled shop/inventory closing through this method.
    // This does not intercept a human pressing Escape or other mods closing UI.
    public static bool TryClose(out SettleResult settlement)
    {
        settlement = Settle();
        if (settlement.Why != "settled")
            return false;

        Main.SetNPCShopIndex(0);
        Main.LocalPlayer.SetTalkNPC(-1);
        if (Main.netMode == Terraria.ID.NetmodeID.MultiplayerClient) NetMessage.SendData(Terraria.ID.MessageID.SyncTalkNPC, number:Main.myPlayer);
        Main.npcChatText = "";
        Main.npcChatCornerItem = 0;
        AiTerra.InventoryUi.Close();
        return true;
    }

    // Partial completion is intentional: funds, stock and cursor capacity can stop it.
    public static int Buy(int itemType, int count)
    {
        int bought = 0;
        while (bought < count && BuyOne(itemType))
            bought++;
        return bought;
    }
}

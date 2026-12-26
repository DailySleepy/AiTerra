using System.IO;
using Microsoft.Xna.Framework;
using Terraria;
using Terraria.Chat;
using Terraria.ID;
using Terraria.Localization;
using Terraria.ModLoader;

namespace AiTerra
{
	// 【武器/职业变更全服系统消息广播】
	// 单人直接弹无前缀彩色系统消息；联机通过 ModPacket(Pk=218) 发给服务端，由服务端调用
	// ChatHelper.BroadcastChatMessage 全服广播（author=255，不触发其他 AI 的 player_chat 唤醒，
	// 且无 <玩家名> 前缀，AI 无法用 /chat 伪造）。
	internal static class WeaponBroadcast
	{
		public const byte Pk = 218;
		static readonly Color MsgColor = new(120, 235, 190);

		public static void Announce(string text)
		{
			if (string.IsNullOrWhiteSpace(text)) return;
			if (text.Length > 240) text = text[..240];
			if (Main.netMode == NetmodeID.SinglePlayer)
			{
				Main.NewText(text, MsgColor);
			}
			else if (Main.netMode == NetmodeID.MultiplayerClient)
			{
				var mod = ModContent.GetInstance<AiTerra>();
				if (mod == null) return;
				var pkt = mod.GetPacket();
				pkt.Write(Pk);
				pkt.Write(text);
				pkt.Send();
			}
			else if (Main.netMode == NetmodeID.Server)
			{
				ChatHelper.BroadcastChatMessage(NetworkText.FromLiteral(text), MsgColor);
			}
		}

		public static void Receive(BinaryReader reader, int whoAmI)
		{
			string text = reader.ReadString();
			if (Main.netMode != NetmodeID.Server || string.IsNullOrWhiteSpace(text)) return;
			if (text.Length > 240) text = text[..240];
			ChatHelper.BroadcastChatMessage(NetworkText.FromLiteral(text), MsgColor);
		}
	}
}

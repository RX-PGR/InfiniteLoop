using AscNet.Common.MsgPack;
using AscNet.Common.Util;
using AscNet.GameServer.Handlers;
using AscNet.Table.V2.share.player;

namespace AscNet.GameServer.Commands
{
    [CommandName("level")]
    internal class LevelCommand : Command
    {
        public LevelCommand(Session session, string[] args, bool validate = true) : base(session, args, validate) { }

        public override string Help => "Command to change the Commandant level or Honor Rank (/level <number|max> | /level honor <1-1000|max>)";

        [Argument(0, @"^[0-9]+$|^max$|^honor$", "The target level (number or 'max'), or 'honor'", ArgumentFlags.IgnoreCase)]
        string Level { get; set; } = string.Empty;

        [Argument(1, @"^[0-9]+$|^max$", "Honor rank (1-1000 or 'max') when using 'honor'", ArgumentFlags.Optional | ArgumentFlags.IgnoreCase)]
        string HonorValue { get; set; } = string.Empty;

        public override void Execute()
        {
            if (Level.Equals("honor", StringComparison.OrdinalIgnoreCase))
            {
                SetHonorLevel();
                return;
            }
            if (!string.IsNullOrEmpty(HonorValue))
                throw new ArgumentException("Unexpected extra argument.");

            List<PlayerTable> playerLevels = TableReaderV2.Parse<PlayerTable>();
            int level = Miscs.ParseIntOr(Level);

            if (Level.Equals("max", StringComparison.OrdinalIgnoreCase))
            {
                session.player.PlayerData.Level = playerLevels.OrderByDescending(x => x.Level).First().Level;
                NotifyPlayerLevel notifyPlayerLevel = new()
                {
                    Level = (int)session.player.PlayerData.Level
                };
                session.SendPush(notifyPlayerLevel);
                session.ExpSanityCheck();
                session.player.Save();
                session.inventory.Save();
                session.character.Save();
                MentorModule.OnPlayerLevelChanged(session);
                P2P.P2PBridge.SyncLocalProfile(session);
            }
            else if (playerLevels.Any(x => x.Level == level))
            {
                if (session.player.PlayerData.Level > level)
                {
                    session.player.PlayerData.Level = level;
                    session.player.Save();
                    P2P.P2PBridge.SyncLocalProfile(session);
                    // Waiting for SendChatResponse, pls fix later
                    Task.Run(() =>
                    {
                        try
                        {
                            // ReconnectPlayerLogout
                            session.SendPush(new ForceLogoutNotify() { Code = 1030 });
                            session.DisconnectProtocol();
                        }
                        catch { }
                    });
                    return;
                }
                session.player.PlayerData.Level = level;
                NotifyPlayerLevel notifyPlayerLevel = new()
                {
                    Level = (int)session.player.PlayerData.Level
                };
                session.SendPush(notifyPlayerLevel);
                session.ExpSanityCheck();
                session.player.Save();
                session.inventory.Save();
                session.character.Save();
                MentorModule.OnPlayerLevelChanged(session);
                P2P.P2PBridge.SyncLocalProfile(session);
            }
            else
            {
                throw new ArgumentException("Invalid Level!");
            }
        }

        private void SetHonorLevel()
        {
            HonorLevelTable[] honorLevels = TableReaderV2.Parse<HonorLevelTable>()
                .OrderBy(x => x.HonorLevel)
                .ToArray();
            if (honorLevels.Length == 0)
                throw new ArgumentException("Honor level table is empty.");

            int minHonor = honorLevels[0].HonorLevel;
            int maxHonor = honorLevels[^1].HonorLevel;
            if (string.IsNullOrEmpty(HonorValue))
                throw new ArgumentException($"Usage: /level honor <{minHonor}-{maxHonor}|max>");

            int targetHonor = HonorValue.Equals("max", StringComparison.OrdinalIgnoreCase)
                ? maxHonor
                : Miscs.ParseIntOr(HonorValue, -1);
            if (!honorLevels.Any(x => x.HonorLevel == targetHonor))
                throw new ArgumentException($"Honor level must be {minHonor}-{maxHonor}.");

            int maxPlayerLevel = SessionExtensions.MaxPlayerLevel;
            bool raisedLevel = maxPlayerLevel > 0 && session.player.PlayerData.Level < maxPlayerLevel;
            if (raisedLevel)
                session.player.PlayerData.Level = maxPlayerLevel;

            long previousHonor = session.player.PlayerData.HonorLevel;
            session.player.PlayerData.HonorLevel = targetHonor;
            session.player.Save();

            if (raisedLevel)
            {
                session.SendPush(new NotifyPlayerLevel { Level = (int)session.player.PlayerData.Level });
                MentorModule.OnPlayerLevelChanged(session);
            }
            if (targetHonor >= previousHonor)
            {
                session.SendPush(new NotifyHonorLevel { HonorLevel = targetHonor });
                TaskModule.SendConditionTypeSync(session, 10117);
            }
            P2P.P2PBridge.SyncLocalProfile(session);
            throw new CommandMessageCallbackException($"Honor level set to {targetHonor}.");
        }
    }
}

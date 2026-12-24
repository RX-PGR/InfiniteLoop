using AscNet.Common.Database;
using AscNet.GameServer.Handlers;
using MongoDB.Driver;

namespace AscNet.GameServer.Commands
{
    public readonly record struct GmCommandResult(int StatusCode, bool IsOnline, string Message, string Language);

    public static class CommandRunner
    {
        public static GmCommandResult ExecuteForUid(long uid, string commandName, string[] args, string? preferredLang = null)
        {
            if (string.IsNullOrWhiteSpace(commandName))
                return new GmCommandResult(400, false, "Missing command name.", preferredLang ?? "en");

            lock (GuildModule.MembershipLock)
            {
                lock (Session.GetPlayerOperationLock(uid))
                {
                    Session? online = Server.Instance.SessionFromUID(uid);
                    if (online is not null && online.IsAuthenticated && online.State is not SessionState.Disconnected)
                    {
                        string lang = CommandI18n.NormalizeLanguage(preferredLang) ?? CommandI18n.GetLanguage(online);
                        return RunOnSession(online, isOnline: true, commandName, args, lang, saveAfter: false);
                    }

                    Player? player = Player.TryFromPlayerId(uid);
                    if (player is null)
                    {
                        string fallbackLang = CommandI18n.NormalizeLanguage(preferredLang) ?? "en";
                        return new GmCommandResult(404, false, CommandI18n.T(fallbackLang, "gm.player_missing"), fallbackLang);
                    }

                    Character? character = Character.collection.Find(x => x.Uid == uid).FirstOrDefault();
                    Stage? stage = Stage.collection.Find(x => x.Uid == uid).FirstOrDefault();
                    Inventory? inventory = Inventory.collection.Find(x => x.Uid == uid).FirstOrDefault();
                    if (character is null || stage is null || inventory is null)
                    {
                        string fallbackLang = CommandI18n.NormalizeLanguage(preferredLang) ?? "en";
                        return new GmCommandResult(400, false, CommandI18n.T(fallbackLang, "gm.player_uninitialized"), fallbackLang);
                    }

                    Session offline = Session.CreateOfflineCommandSession(player, character, stage, inventory);
                    using var dummyClient = offline.client;
                    string offlineLang = CommandI18n.NormalizeLanguage(preferredLang) ?? CommandI18n.GetLanguage(offline);
                    return RunOnSession(offline, isOnline: false, commandName, args, offlineLang, saveAfter: true);
                }
            }
        }

        private static GmCommandResult RunOnSession(
            Session session,
            bool isOnline,
            string commandName,
            string[] args,
            string effectiveLang,
            bool saveAfter)
        {
            string normalizedCmd = commandName.Trim().TrimStart('/').ToLowerInvariant();
            using IDisposable? langScope = normalizedCmd == "lang" ? null : CommandI18n.PushLanguageOverride(effectiveLang);
            try
            {
                Command? cmd = CommandFactory.CreateCommand(normalizedCmd, session, args);
                if (cmd is null)
                    return new GmCommandResult(404, isOnline, CommandI18n.T(effectiveLang, "chat.invalid_command", normalizedCmd), effectiveLang);

                cmd.Execute();
                if (saveAfter)
                    session.Save();

                string resultLang = normalizedCmd == "lang" ? CommandI18n.GetLanguage(session) : effectiveLang;
                return new GmCommandResult(200, isOnline, CommandI18n.T(resultLang, "chat.executed"), resultLang);
            }
            catch (CommandMessageCallbackException ex)
            {
                if (saveAfter)
                    session.Save();

                string resultLang = normalizedCmd == "lang" ? CommandI18n.GetLanguage(session) : effectiveLang;
                return new GmCommandResult(200, isOnline, CommandI18n.LocalizeFeedback(resultLang, ex.Message), resultLang);
            }
            catch (ArgumentException ex)
            {
                return new GmCommandResult(400, isOnline, CommandI18n.LocalizeFeedback(effectiveLang, ex.Message), effectiveLang);
            }
            catch (Exception ex)
            {
                string detail = CommandI18n.LocalizeFeedback(effectiveLang, ex.Message);
                return new GmCommandResult(400, isOnline, CommandI18n.T(effectiveLang, "chat.failed", normalizedCmd, detail), effectiveLang);
            }
        }
    }
}

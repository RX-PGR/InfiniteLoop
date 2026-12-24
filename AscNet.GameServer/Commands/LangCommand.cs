namespace AscNet.GameServer.Commands
{
    [CommandName("lang")]
    internal class LangCommand : Command
    {
        public LangCommand(Session session, string[] args, bool validate = true) : base(session, args, validate) { }

        public override string Help => "View or switch the language of server GM command responses (en, zh-CN, zh-TW, ja, ko).";

        [Argument(0, @"^(en|en-us|english|zh-cn|zh_cn|zh|cn|chs|zh-hans|zh-tw|zh_tw|tw|cht|hant|zh-hant|ja|ja-jp|jp|japanese|ko|ko-kr|kr|korean)$",
            "Target language (en, zh-CN, zh-TW, ja, ko)",
            ArgumentFlags.Optional | ArgumentFlags.IgnoreCase)]
        string Language { get; set; } = string.Empty;

        public override void Execute()
        {
            if (string.IsNullOrEmpty(Language))
            {
                string current = CommandI18n.GetLanguage(session);
                throw new CommandMessageCallbackException(CommandI18n.T(current, "lang.current", current));
            }

            string normalized = CommandI18n.NormalizeLanguage(Language)!;
            CommandI18n.SetLanguage(session, normalized);
            throw new CommandMessageCallbackException(CommandI18n.T(normalized, "lang.updated", normalized));
        }
    }
}

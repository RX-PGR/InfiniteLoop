using System.Collections.Concurrent;
using System.Reflection;
using System.Text.RegularExpressions;
using AscNet.Common.Database;
using Newtonsoft.Json.Linq;

namespace AscNet.GameServer.Commands
{
    public static partial class CommandI18n
    {
        public static readonly string[] SupportedLanguages = ["en", "zh-CN", "zh-TW", "ja", "ko"];

        private static readonly ConcurrentDictionary<long, string> PlayerLanguages = new();
        private static readonly AsyncLocal<string?> LanguageOverride = new();

        public static IDisposable PushLanguageOverride(string? language)
        {
            string? previous = LanguageOverride.Value;
            LanguageOverride.Value = NormalizeLanguage(language);
            return new OverrideScope(previous);
        }

        private sealed class OverrideScope(string? previous) : IDisposable
        {
            public void Dispose() => LanguageOverride.Value = previous;
        }

        private static readonly Lazy<JObject> LoadedSpec = new(() =>
        {
            Assembly asm = typeof(CommandI18n).Assembly;
            using Stream? stream = asm.GetManifestResourceStream("XAscNetMenuSpec.lua");
            if (stream is null)
                return new JObject();
            using StreamReader reader = new(stream);
            string lua = reader.ReadToEnd();
            int start = lua.IndexOf("[==[", StringComparison.Ordinal);
            int end = lua.LastIndexOf("]==]", StringComparison.Ordinal);
            if (start < 0 || end <= start + 4)
                return new JObject();
            return JObject.Parse(lua[(start + 4)..end]);
        });

        public static JObject GetMenuSpec() => LoadedSpec.Value;

        public static string? NormalizeLanguage(string? raw)
        {
            if (string.IsNullOrWhiteSpace(raw))
                return null;

            return raw.Trim().ToLowerInvariant() switch
            {
                "en" or "en-us" or "english" => "en",
                "zh-cn" or "zh_cn" or "zh" or "cn" or "chs" or "zh-hans" => "zh-CN",
                "zh-tw" or "zh_tw" or "tw" or "cht" or "hant" or "zh-hant" => "zh-TW",
                "ja" or "ja-jp" or "jp" or "japanese" => "ja",
                "ko" or "ko-kr" or "kr" or "korean" => "ko",
                _ => null
            };
        }

        public static string GetLanguage(Session? session)
        {
            if (LanguageOverride.Value is { Length: > 0 } overridden)
                return overridden;

            if (session?.player is not { } player)
                return "en";

            long uid = player.PlayerData.Id;
            if (PlayerLanguages.TryGetValue(uid, out string? cached))
                return cached;

            string? persisted = null;
            try
            {
                persisted = Account.FromUID(uid)?.CommandLang;
            }
            catch
            {
                // Unit tests may run without an Account collection entry.
            }

            string normalized = NormalizeLanguage(persisted) ?? "en";
            PlayerLanguages[uid] = normalized;
            return normalized;
        }

        public static void SetLanguage(Session session, string language)
        {
            string normalized = NormalizeLanguage(language)
                ?? throw new ArgumentException($"Unsupported language: {language}");
            long uid = session.player.PlayerData.Id;
            PlayerLanguages[uid] = normalized;
            try
            {
                Account.SetCommandLang(uid, normalized);
            }
            catch
            {
                // Ignore persistence errors in isolated unit tests without accounts table.
            }
        }

        public static void SetLanguageForUid(long uid, string language)
        {
            string normalized = NormalizeLanguage(language)
                ?? throw new ArgumentException($"Unsupported language: {language}");
            PlayerLanguages[uid] = normalized;
            Account.SetCommandLang(uid, normalized);
        }

        public static string? GetSpecText(string key, string lang)
        {
            JObject? text = LoadedSpec.Value["text"] as JObject;
            if (text?[key] is not JObject entry)
                return null;
            return (string?)entry[lang] ?? (string?)entry["en"];
        }

        public static string GetCommandHelp(string commandName, string lang, string fallbackEnglish)
        {
            if (lang == "en")
                return fallbackEnglish;

            if (GetSpecText($"c.{commandName}.help", lang) is { Length: > 0 } specHelp)
                return specHelp;

            return commandName switch
            {
                "wz" => GetSpecText("c.warzone.help", lang) ?? fallbackEnglish,
                "arenaforge" or "af" => T(lang, "af.help"),
                _ => fallbackEnglish
            };
        }

        public static string T(string lang, string key, params object[] args)
        {
            string effectiveLang = NormalizeLanguage(lang) ?? "en";
            string template = Messages.TryGetValue(key, out var map)
                ? (map.TryGetValue(effectiveLang, out string? value) ? value : map["en"])
                : key;

            return args.Length > 0 ? string.Format(template, args) : template;
        }

        public static string LocalizeFeedback(string lang, string message)
        {
            string effectiveLang = NormalizeLanguage(lang) ?? "en";
            if (effectiveLang == "en" || string.IsNullOrEmpty(message))
                return message;

            if (ExactTranslations.TryGetValue(message, out var exactMap)
                && exactMap.TryGetValue(effectiveLang, out string? exact))
                return exact;

            if (message.StartsWith("Unknown command /", StringComparison.Ordinal) && message.EndsWith('.'))
            {
                string cmd = message["Unknown command /".Length..^1];
                return T(effectiveLang, "help.unknown", cmd);
            }

            if (message.StartsWith("Usage: ", StringComparison.Ordinal))
                return T(effectiveLang, "prefix.usage") + message["Usage: ".Length..];

            if (message.StartsWith("Rejected: ", StringComparison.Ordinal))
                return T(effectiveLang, "prefix.rejected") + LocalizeRejectionReason(effectiveLang, message["Rejected: ".Length..]);

            if (SceneUnlockedRegex().Match(message) is { Success: true } sceneMatch)
                return T(effectiveLang, "fb.scene_unlocked", sceneMatch.Groups[1].Value);

            if (BorderPactRegex().Match(message) is { Success: true } borderMatch)
                return T(effectiveLang, "fb.border_cleared", borderMatch.Groups[1].Value, borderMatch.Groups[2].Value);

            if (SequencePactRegex().Match(message) is { Success: true } seqMatch)
                return T(effectiveLang, "fb.seq_cleared", seqMatch.Groups[1].Value);

            if (MaxedEquipRegex().Match(message) is { Success: true } maxEqMatch)
                return T(effectiveLang, "fb.maxed_equips", maxEqMatch.Groups[1].Value, maxEqMatch.Groups[2].Value);

            if (SetEquipLevelRegex().Match(message) is { Success: true } setLvMatch)
                return T(effectiveLang, "fb.set_equip_level", setLvMatch.Groups[1].Value, setLvMatch.Groups[2].Value);

            if (SetEquipBtRegex().Match(message) is { Success: true } setBtMatch)
                return T(effectiveLang, "fb.set_equip_bt", setBtMatch.Groups[1].Value, setBtMatch.Groups[2].Value);

            if (HonorSetRegex().Match(message) is { Success: true } honorMatch)
                return T(effectiveLang, "fb.honor_set", honorMatch.Groups[1].Value);

            return message;
        }

        private static string LocalizeRejectionReason(string lang, string reason)
        {
            if (ExactTranslations.TryGetValue(reason, out var exactMap)
                && exactMap.TryGetValue(lang, out string? exact))
                return exact;
            return reason;
        }

        [GeneratedRegex(@"^Unlocked (\d+) scene background\(s\)\.$")]
        private static partial Regex SceneUnlockedRegex();

        [GeneratedRegex(@"^Cleared all (\d+) Border Pact chapters \((\d+) groups\)\.$")]
        private static partial Regex BorderPactRegex();

        [GeneratedRegex(@"^Cleared all (\d+) Sequence Pact chapters\.$")]
        private static partial Regex SequencePactRegex();

        [GeneratedRegex(@"^Maxed (\d+) equip\(s\): (.+)\.$")]
        private static partial Regex MaxedEquipRegex();

        [GeneratedRegex(@"^Set level on (\d+) equip\(s\): (.+)\.$")]
        private static partial Regex SetEquipLevelRegex();

        [GeneratedRegex(@"^Set breakthrough on (\d+) equip\(s\): (.+)\.$")]
        private static partial Regex SetEquipBtRegex();

        [GeneratedRegex(@"^Honor level set to (\d+)\.$")]
        private static partial Regex HonorSetRegex();

        private static readonly Dictionary<string, Dictionary<string, string>> Messages = new()
        {
            ["gm.player_missing"] = new()
            {
                ["en"] = "Player not found or has never logged into the game yet.",
                ["zh-CN"] = "未找到该玩家档案，或该账号尚未进过一次游戏。",
                ["zh-TW"] = "找不到該玩家檔案，或該帳號尚未進入過一次遊戲。",
                ["ja"] = "プレイヤーが見つからないか、まだ一度もゲームにログインしていません。",
                ["ko"] = "플레이어를 찾을 수 없거나 아직 게임에 한 번도 로그인하지 않았습니다."
            },
            ["gm.player_uninitialized"] = new()
            {
                ["en"] = "Account has not entered the game yet; please log in once first.",
                ["zh-CN"] = "该账号尚未初始化游戏角色数据，请先登录一次游戏。",
                ["zh-TW"] = "該帳號尚未初始化遊戲角色資料，請先登入一次遊戲。",
                ["ja"] = "アカウントのゲームデータが未初期化です。先に一度ログインしてください。",
                ["ko"] = "계정의 게임 데이터가 초기화되지 않았습니다. 먼저 한 번 로그인하세요."
            },
            ["chat.disabled"] = new()
            {
                ["en"] = "Commands are disabled on this server.",
                ["zh-CN"] = "当前服务器已禁用指令。",
                ["zh-TW"] = "目前伺服器已停用指令。",
                ["ja"] = "このサーバーではコマンドが無効になっています。",
                ["ko"] = "이 서버에서는 명령어가 비활성화되어 있습니다."
            },
            ["chat.invalid_command"] = new()
            {
                ["en"] = "Invalid command {0}, try /help",
                ["zh-CN"] = "无效指令 {0}，请输入 /help 查看可用指令",
                ["zh-TW"] = "無效指令 {0}，請輸入 /help 查看可用指令",
                ["ja"] = "無効なコマンドです: {0}。/help を確認してください",
                ["ko"] = "잘못된 명령어 {0}입니다. /help 를 입력해 보세요"
            },
            ["chat.executed"] = new()
            {
                ["en"] = "Command executed!",
                ["zh-CN"] = "指令执行成功！",
                ["zh-TW"] = "指令執行成功！",
                ["ja"] = "コマンドを実行しました！",
                ["ko"] = "명령어가 실행되었습니다!"
            },
            ["chat.failed"] = new()
            {
                ["en"] = "Command {0} failed to execute!, {1}",
                ["zh-CN"] = "指令 {0} 执行失败：{1}",
                ["zh-TW"] = "指令 {0} 執行失敗：{1}",
                ["ja"] = "コマンド {0} の実行に失敗しました: {1}",
                ["ko"] = "명령어 {0} 실행 실패: {1}"
            },
            ["validate.length"] = new()
            {
                ["en"] = "Invalid args length!",
                ["zh-CN"] = "参数数量不正确！",
                ["zh-TW"] = "參數數量不正確！",
                ["ja"] = "引数の数が正しくありません！",
                ["ko"] = "인수 개수가 올바르지 않습니다!"
            },
            ["validate.required"] = new()
            {
                ["en"] = "Argument {0} is required!",
                ["zh-CN"] = "缺少必填参数 {0}！",
                ["zh-TW"] = "缺少必填參數 {0}！",
                ["ja"] = "必須引数 {0} が不足しています！",
                ["ko"] = "필수 인수 {0}이(가) 누락되었습니다!"
            },
            ["validate.invalid"] = new()
            {
                ["en"] = "Argument {0} is invalid!",
                ["zh-CN"] = "参数 {0} 格式无效！",
                ["zh-TW"] = "參數 {0} 格式無效！",
                ["ja"] = "引数 {0} の形式が無効です！",
                ["ko"] = "인수 {0}의 형식이 올바르지 않습니다!"
            },
            ["help.unknown"] = new()
            {
                ["en"] = "Unknown command /{0}.",
                ["zh-CN"] = "未知指令 /{0}。",
                ["zh-TW"] = "未知指令 /{0}。",
                ["ja"] = "不明なコマンド /{0} です。",
                ["ko"] = "알 수 없는 명령어 /{0}입니다."
            },
            ["help.available"] = new()
            {
                ["en"] = "Available commands:",
                ["zh-CN"] = "可用指令列表：",
                ["zh-TW"] = "可用指令清單：",
                ["ja"] = "利用可能なコマンド一覧:",
                ["ko"] = "사용 가능한 명령어 목록:"
            },
            ["help.footer"] = new()
            {
                ["en"] = "Use /help <command> for details.",
                ["zh-CN"] = "输入 /help <指令名> 查看详细参数说明；使用 /lang <语言> 切换语言。",
                ["zh-TW"] = "輸入 /help <指令名稱> 查看詳細參數說明；使用 /lang <語言> 切換語言。",
                ["ja"] = "詳細は /help <コマンド> で確認できます。言語変更は /lang <言語> を使用してください。",
                ["ko"] = "자세한 내용은 /help <명령어>로 확인하세요. 언어 변경은 /lang <언어>를 사용하세요."
            },
            ["help.no_desc"] = new()
            {
                ["en"] = "No description available.",
                ["zh-CN"] = "暂无说明。",
                ["zh-TW"] = "暫無說明。",
                ["ja"] = "説明はありません。",
                ["ko"] = "설명이 없습니다."
            },
            ["af.help"] = new()
            {
                ["en"] = "Custom boss-rush encounter composer: /arenaforge arm <code> | clear | status | pb [code]",
                ["zh-CN"] = "自定义 Boss 连战配置：/arenaforge arm <代码> | clear | status | pb [代码]",
                ["zh-TW"] = "自訂 Boss 連戰配置：/arenaforge arm <代碼> | clear | status | pb [代碼]",
                ["ja"] = "カスタムボス連戦コンポーザー: /arenaforge arm <コード> | clear | status | pb [コード]",
                ["ko"] = "커스텀 보스 러시 설정: /arenaforge arm <코드> | clear | status | pb [코드]"
            },
            ["lang.current"] = new()
            {
                ["en"] = "Current command language: {0}. Available: en, zh-CN, zh-TW, ja, ko. Usage: /lang <language>",
                ["zh-CN"] = "当前指令语言：{0}。可选语言：en、zh-CN、zh-TW、ja、ko。用法：/lang <语言>",
                ["zh-TW"] = "目前指令語言：{0}。可選語言：en、zh-CN、zh-TW、ja、ko。用法：/lang <語言>",
                ["ja"] = "現在のコマンド言語: {0}。利用可能: en, zh-CN, zh-TW, ja, ko。使い方: /lang <言語>",
                ["ko"] = "현재 명령어 언어: {0}. 사용 가능: en, zh-CN, zh-TW, ja, ko. 사용법: /lang <언어>"
            },
            ["lang.updated"] = new()
            {
                ["en"] = "Command language switched to {0}.",
                ["zh-CN"] = "指令语言已切换为：{0}（简体中文）。",
                ["zh-TW"] = "指令語言已切換為：{0}（繁體中文）。",
                ["ja"] = "コマンド言語を {0}（日本語）に切り替えました。",
                ["ko"] = "명령어 언어가 {0}(한국어)로 변경되었습니다."
            },
            ["prefix.usage"] = new()
            {
                ["en"] = "Usage: ",
                ["zh-CN"] = "用法：",
                ["zh-TW"] = "用法：",
                ["ja"] = "使い方: ",
                ["ko"] = "사용법: "
            },
            ["prefix.rejected"] = new()
            {
                ["en"] = "Rejected: ",
                ["zh-CN"] = "已拒绝：",
                ["zh-TW"] = "已拒絕：",
                ["ja"] = "拒否: ",
                ["ko"] = "거부됨: "
            },
            ["fb.scene_unlocked"] = new()
            {
                ["en"] = "Unlocked {0} scene background(s).",
                ["zh-CN"] = "已解锁 {0} 个大厅场景背景。",
                ["zh-TW"] = "已解鎖 {0} 個大廳場景背景。",
                ["ja"] = "ホーム背景を {0} 件解放しました。",
                ["ko"] = "로비 배경 {0}개를 해금했습니다."
            },
            ["fb.border_cleared"] = new()
            {
                ["en"] = "Cleared all {0} Border Pact chapters ({1} groups).",
                ["zh-CN"] = "已通关全部 {0} 个边界公约章节（共 {1} 组）。",
                ["zh-TW"] = "已通關全部 {0} 個邊界公約章節（共 {1} 組）。",
                ["ja"] = "境界条約の全 {0} 章（{1} グループ）をクリアしました。",
                ["ko"] = "경계 조약 전체 {0}장({1}개 그룹)을 클리어했습니다."
            },
            ["fb.seq_cleared"] = new()
            {
                ["en"] = "Cleared all {0} Sequence Pact chapters.",
                ["zh-CN"] = "已通关全部 {0} 个列阵公约章节。",
                ["zh-TW"] = "已通關全部 {0} 個列陣公約章節。",
                ["ja"] = "序列条約の全 {0} 章をクリアしました。",
                ["ko"] = "서열 조약 전체 {0}장을 클리어했습니다."
            },
            ["fb.maxed_equips"] = new()
            {
                ["en"] = "Maxed {0} equip(s): {1}.",
                ["zh-CN"] = "已拉满 {0} 件装备：{1}。",
                ["zh-TW"] = "已拉滿 {0} 件裝備：{1}。",
                ["ja"] = "{0} 件の装備を最大化しました: {1}。",
                ["ko"] = "장비 {0}개를 최대 강화했습니다: {1}."
            },
            ["fb.set_equip_level"] = new()
            {
                ["en"] = "Set level on {0} equip(s): {1}.",
                ["zh-CN"] = "已设置 {0} 件装备等级：{1}。",
                ["zh-TW"] = "已設定 {0} 件裝備等級：{1}。",
                ["ja"] = "{0} 件の装備レベルを設定しました: {1}。",
                ["ko"] = "장비 {0}개의 레벨을 설정했습니다: {1}."
            },
            ["fb.set_equip_bt"] = new()
            {
                ["en"] = "Set breakthrough on {0} equip(s): {1}.",
                ["zh-CN"] = "已设置 {0} 件装备突破阶段：{1}。",
                ["zh-TW"] = "已設定 {0} 件裝備突破階段：{1}。",
                ["ja"] = "{0} 件の装備突破段階を設定しました: {1}。",
                ["ko"] = "장비 {0}개의 돌파 단계를 설정했습니다: {1}."
            },
            ["fb.honor_set"] = new()
            {
                ["en"] = "Honor level set to {0}.",
                ["zh-CN"] = "已将荣誉等级设为 {0}。",
                ["zh-TW"] = "已將榮譽等級設為 {0}。",
                ["ja"] = "名誉ランクを {0} に設定しました。",
                ["ko"] = "명예 등급을 {0}(으)로 설정했습니다."
            }
        };

        private static readonly Dictionary<string, Dictionary<string, string>> ExactTranslations = new()
        {
            ["All scene backgrounds are already unlocked."] = new()
            {
                ["zh-CN"] = "所有大厅场景背景已全部解锁。",
                ["zh-TW"] = "所有大廳場景背景已全部解鎖。",
                ["ja"] = "すべてのホーム背景はすでに解放済みです。",
                ["ko"] = "모든 로비 배경이 이미 해금되어 있습니다."
            },
            ["Failed to persist scene unlocks."] = new()
            {
                ["zh-CN"] = "保存场景解锁状态失败。",
                ["zh-TW"] = "儲存場景解鎖狀態失敗。",
                ["ja"] = "背景解放状態の保存に失敗しました。",
                ["ko"] = "배경 해금 저장에 실패했습니다."
            },
            ["Invalid Level!"] = new()
            {
                ["zh-CN"] = "无效的指挥官等级！",
                ["zh-TW"] = "無效的指揮官等級！",
                ["ja"] = "無効な指揮官レベルです！",
                ["ko"] = "유효하지 않은 지휘관 레벨입니다!"
            },
            ["Player is offline!"] = new()
            {
                ["zh-CN"] = "玩家当前不在线！",
                ["zh-TW"] = "玩家目前不在線上！",
                ["ja"] = "プレイヤーはオフラインです！",
                ["ko"] = "플레이어가 오프라인 상태입니다!"
            },
            ["Arena Forge is not armed. Use /arenaforge arm <AF1:...>"] = new()
            {
                ["zh-CN"] = "未装配 Arena Forge 配置，请使用 /arenaforge arm <AF1:...>",
                ["zh-TW"] = "尚未裝備 Arena Forge 配置，請使用 /arenaforge arm <AF1:...>",
                ["ja"] = "Arena Forge がセットされていません。/arenaforge arm <AF1:...> を使用してください。",
                ["ko"] = "Arena Forge가 설정되지 않았습니다. /arenaforge arm <AF1:...> 를 사용하세요."
            },
            ["No Arena Forge PBs recorded yet."] = new()
            {
                ["zh-CN"] = "暂无 Arena Forge 个人最佳纪录。",
                ["zh-TW"] = "暫無 Arena Forge 個人最佳紀錄。",
                ["ja"] = "Arena Forge の自己ベスト記録はまだありません。",
                ["ko"] = "아직 Arena Forge 최고 기록이 없습니다."
            },
            ["Specify a target amount: a number or 'max'."] = new()
            {
                ["zh-CN"] = "请指定数量：数字或 'max'。",
                ["zh-TW"] = "請指定數量：數字或 'max'。",
                ["ja"] = "数量（数値または 'max'）を指定してください。",
                ["ko"] = "수량(숫자 또는 'max')을 지정하세요."
            }
        };
    }
}

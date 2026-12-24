using System.Net;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using AscNet.Common.Database;
using AscNet.Common.Util;
using AscNet.GameServer;
using AscNet.GameServer.Commands;
using AscNet.Table.V2.share.character;
using AscNet.Table.V2.share.chat;
using AscNet.Table.V2.share.dormitory.furniture;
using AscNet.Table.V2.share.equip;
using AscNet.Table.V2.share.fuben;
using AscNet.Table.V2.share.headportrait;
using AscNet.Table.V2.share.item;
using AscNet.Table.V2.share.medal;
using AscNet.Table.V2.share.nameplate;
using AscNet.Table.V2.share.partner;
using AscNet.Table.V2.share.scoretitle;
using MongoDB.Driver;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace AscNet.SDKServer.Controllers
{
    public class GmWebController : IRegisterable
    {
        public const string GmPasswordEnv = "ASCNET_GM_WEB_PASSWORD";
        private const string CookieName = "ascnet_gm_session";
        private static readonly byte[] EphemeralSecret = RandomNumberGenerator.GetBytes(32);

        private sealed record GmAuthLoginBody([JsonProperty("password")] string? Password);
        private sealed record GmExecBody(
            [JsonProperty("uid")] long Uid,
            [JsonProperty("command")] string? Command,
            [JsonProperty("args")] string[]? Args,
            [JsonProperty("rawLine")] string? RawLine,
            [JsonProperty("lang")] string? Lang);
        private sealed record GmLangBody(
            [JsonProperty("uid")] long Uid,
            [JsonProperty("lang")] string? Lang);

        private static string? GetConfiguredPassword()
        {
            string? gmPwd = Environment.GetEnvironmentVariable(GmPasswordEnv);
            if (!string.IsNullOrWhiteSpace(gmPwd))
                return gmPwd.Trim();
            string? apiKey = Environment.GetEnvironmentVariable(PublicHostingPolicy.AdminApiKeyEnv);
            return string.IsNullOrWhiteSpace(apiKey) ? null : apiKey.Trim();
        }

        private static bool IsAuthRequired(HttpContext ctx)
        {
            if (GetConfiguredPassword() is not null)
                return true;

            IPAddress? remote = ctx.Connection.RemoteIpAddress;
            return remote is not null && !IPAddress.IsLoopback(remote);
        }

        private static bool VerifyPassword(string? provided)
        {
            string? expected = GetConfiguredPassword();
            if (expected is null || string.IsNullOrEmpty(provided))
                return false;

            byte[] expectedHash = SHA256.HashData(Encoding.UTF8.GetBytes(expected));
            byte[] providedHash = SHA256.HashData(Encoding.UTF8.GetBytes(provided));
            return CryptographicOperations.FixedTimeEquals(expectedHash, providedHash);
        }

        private static string ComputeSessionToken(string password)
        {
            byte[] key = SHA256.HashData(EphemeralSecret.Concat(Encoding.UTF8.GetBytes(password)).ToArray());
            return Convert.ToHexString(HMACSHA256.HashData(key, Encoding.UTF8.GetBytes("ascnet-gm-web-v1"))).ToLowerInvariant();
        }

        private static bool IsAuthorized(HttpContext ctx)
        {
            string? configured = GetConfiguredPassword();
            if (configured is null)
                return ctx.Connection.RemoteIpAddress is { } ip && IPAddress.IsLoopback(ip);

            if (ctx.Request.Headers.TryGetValue(PublicHostingPolicy.AdminApiKeyHeaderName, out var hdr)
                && hdr.Count == 1
                && VerifyPassword(hdr[0]))
            {
                return true;
            }

            if (ctx.Request.Cookies.TryGetValue(CookieName, out string? cookieVal) && !string.IsNullOrEmpty(cookieVal))
            {
                string expected = ComputeSessionToken(configured);
                byte[] a = Encoding.UTF8.GetBytes(expected);
                byte[] b = Encoding.UTF8.GetBytes(cookieVal);
                return a.Length == b.Length && CryptographicOperations.FixedTimeEquals(a, b);
            }

            return false;
        }

        private static IResult ForbiddenJson() => Results.Json(new { msg = "Unauthorized" }, statusCode: StatusCodes.Status401Unauthorized);

        public static void Register(WebApplication app)
        {
            app.MapGet("/gm", ServeHtml);

            app.MapGet("/api/gm/auth/status", (HttpContext ctx) =>
                Results.Json(new
                {
                    authRequired = IsAuthRequired(ctx),
                    authenticated = IsAuthorized(ctx)
                }));

            app.MapPost("/api/gm/auth/login", async (HttpContext ctx) =>
            {
                if (!AccountController.TryCheckSharedAuthRateLimit(ctx))
                    return Results.Json(new { msg = "Too many requests" }, statusCode: StatusCodes.Status429TooManyRequests);

                string? configured = GetConfiguredPassword();
                if (configured is null)
                {
                    if (ctx.Connection.RemoteIpAddress is { } ip && IPAddress.IsLoopback(ip))
                        return Results.Json(new { ok = true });
                    return Results.Json(new { msg = "GM password not configured on server" }, statusCode: StatusCodes.Status403Forbidden);
                }

                GmAuthLoginBody? body;
                try
                {
                    body = await ReadJsonBodyAsync<GmAuthLoginBody>(ctx);
                }
                catch
                {
                    return Results.BadRequest(new { msg = "Invalid request body" });
                }

                if (!VerifyPassword(body?.Password))
                    return ForbiddenJson();

                string token = ComputeSessionToken(configured);
                ctx.Response.Cookies.Append(CookieName, token, new CookieOptions
                {
                    HttpOnly = true,
                    SameSite = SameSiteMode.Lax,
                    IsEssential = true,
                    Path = "/",
                    MaxAge = TimeSpan.FromDays(7)
                });
                return Results.Json(new { ok = true });
            });

            app.MapPost("/api/gm/auth/logout", (HttpContext ctx) =>
            {
                ctx.Response.Cookies.Delete(CookieName, new CookieOptions { Path = "/" });
                return Results.Json(new { ok = true });
            });

            app.MapGet("/api/gm/spec", (HttpContext ctx) =>
            {
                if (!IsAuthorized(ctx)) return ForbiddenJson();
                return Results.Text(CommandI18n.GetMenuSpec().ToString(Formatting.None), "application/json; charset=utf-8");
            });

            app.MapGet("/api/gm/players", (HttpContext ctx) =>
            {
                if (!IsAuthorized(ctx)) return ForbiddenJson();

                List<Account> accounts = Account.collection.Find(a => !a.DeletionPending).ToList()
                    .OrderBy(a => a.Uid)
                    .ToList();

                Dictionary<long, Player> playersById = Player.collection.Find(FilterDefinition<Player>.Empty).ToList()
                    .ToDictionary(p => p.PlayerData.Id);

                var list = accounts.Select(acct =>
                {
                    Session? online = Server.Instance.SessionFromUID(acct.Uid);
                    Player? p = online?.player ?? playersById.GetValueOrDefault(acct.Uid);
                    return new
                    {
                        uid = acct.Uid,
                        username = acct.Username,
                        name = p?.PlayerData.Name ?? string.Empty,
                        level = p?.PlayerData.Level ?? 0,
                        online = online is not null && online.IsAuthenticated,
                        lang = CommandI18n.NormalizeLanguage(acct.CommandLang) ?? "en"
                    };
                });

                return Results.Json(new { players = list });
            });

            app.MapGet("/api/gm/lookup", (HttpContext ctx) =>
            {
                if (!IsAuthorized(ctx)) return ForbiddenJson();
                string kind = ctx.Request.Query["kind"].ToString().Trim();
                string query = ctx.Request.Query["q"].ToString().Trim();
                long.TryParse(ctx.Request.Query["uid"].ToString(), out long uid);

                var items = LookupItems(kind, query, uid);
                return Results.Json(new { items });
            });

            app.MapPost("/api/gm/lang", async (HttpContext ctx) =>
            {
                if (!IsAuthorized(ctx)) return ForbiddenJson();
                GmLangBody? body = await ReadJsonBodyAsync<GmLangBody>(ctx);
                if (body is null || body.Uid <= 0)
                    return Results.BadRequest(new { msg = "Invalid uid" });
                string? normalized = CommandI18n.NormalizeLanguage(body.Lang);
                if (normalized is null)
                    return Results.BadRequest(new { msg = "Unsupported language" });

                CommandI18n.SetLanguageForUid(body.Uid, normalized);
                return Results.Json(new { ok = true, lang = normalized });
            });

            app.MapPost("/api/gm/exec", async (HttpContext ctx) =>
            {
                if (!IsAuthorized(ctx)) return ForbiddenJson();
                GmExecBody? body = await ReadJsonBodyAsync<GmExecBody>(ctx);
                if (body is null || body.Uid <= 0)
                    return Results.BadRequest(new { message = "Missing target uid." });

                string commandName;
                string[] args;
                if (!string.IsNullOrWhiteSpace(body.RawLine))
                {
                    string trimmed = body.RawLine.Trim();
                    if (trimmed.StartsWith('/'))
                        trimmed = trimmed[1..];
                    string[] parts = trimmed.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                    if (parts.Length == 0)
                        return Results.BadRequest(new { message = "Empty command." });
                    commandName = parts[0];
                    args = parts[1..];
                }
                else
                {
                    commandName = body.Command ?? string.Empty;
                    args = body.Args ?? [];
                }

                GmCommandResult result = CommandRunner.ExecuteForUid(body.Uid, commandName, args, body.Lang);
                return Results.Json(
                    new
                    {
                        ok = result.StatusCode == 200,
                        online = result.IsOnline,
                        lang = result.Language,
                        message = result.Message
                    },
                    statusCode: result.StatusCode);
            });
        }

        private static IResult ServeHtml(HttpContext ctx)
        {
            ctx.Response.Headers.CacheControl = "no-store";
            Assembly asm = typeof(GmWebController).Assembly;
            using Stream? stream = asm.GetManifestResourceStream("gm.html");
            if (stream is null)
                return Results.NotFound("gm.html resource missing");
            using StreamReader reader = new(stream, Encoding.UTF8);
            return Results.Text(reader.ReadToEnd(), "text/html; charset=utf-8");
        }

        private static async Task<T?> ReadJsonBodyAsync<T>(HttpContext ctx)
        {
            using StreamReader reader = new(ctx.Request.Body, Encoding.UTF8);
            string raw = await reader.ReadToEndAsync(ctx.RequestAborted);
            return JsonConvert.DeserializeObject<T>(raw);
        }

        private static List<object> LookupItems(string kind, string query, long uid)
        {
            const int maxResults = 25;
            bool HasQuery = !string.IsNullOrWhiteSpace(query);
            bool Match(long id, params string?[] fields)
            {
                if (!HasQuery)
                    return true;
                if (id.ToString().Contains(query, StringComparison.OrdinalIgnoreCase))
                    return true;
                foreach (string? f in fields)
                {
                    if (!string.IsNullOrEmpty(f) && f.Contains(query, StringComparison.OrdinalIgnoreCase))
                        return true;
                }
                return false;
            }

            List<object> results = new(maxResults);
            switch (kind)
            {
                case "item":
                    foreach (var row in TableReaderV2.Parse<ItemTable>())
                    {
                        if (!Match(row.Id, row.Name)) continue;
                        results.Add(new { id = row.Id, name = row.Name ?? $"Item #{row.Id}", hint = $"Q{row.Quality}" });
                        if (results.Count >= maxResults) break;
                    }
                    break;

                case "equip":
                    foreach (var row in TableReaderV2.Parse<EquipTable>())
                    {
                        if (!Match(row.Id, row.Name, row.LogName)) continue;
                        string hint = row.Site == 0 ? $"{row.Star}★ Weapon" : $"{row.Star}★ Slot {row.Site} · Suit {row.SuitId}";
                        results.Add(new { id = row.Id, name = row.Name ?? row.LogName ?? $"Equip #{row.Id}", hint });
                        if (results.Count >= maxResults) break;
                    }
                    break;

                case "equip-suit":
                    foreach (var grp in TableReaderV2.Parse<EquipTable>()
                        .Where(e => e.SuitId > 0 && e.Quality == 6)
                        .GroupBy(e => e.SuitId)
                        .OrderBy(g => g.Key))
                    {
                        string sampleName = grp.FirstOrDefault()?.Name ?? $"Suit #{grp.Key}";
                        if (!Match(grp.Key, sampleName)) continue;
                        results.Add(new { id = grp.Key, name = sampleName, hint = $"6★ Suit · {grp.Count()} pcs" });
                        if (results.Count >= maxResults) break;
                    }
                    break;

                case "character":
                    foreach (var row in TableReaderV2.Parse<CharacterTable>().Where(c => Character.IsOwnableCharacter((uint)c.Id)))
                    {
                        string fullName = string.IsNullOrEmpty(row.TradeName) ? row.Name : $"{row.Name} · {row.TradeName}";
                        if (!Match(row.Id, row.Name, row.TradeName, row.LogName, row.EnName)) continue;
                        results.Add(new { id = row.Id, name = fullName, hint = row.Code ?? "" });
                        if (results.Count >= maxResults) break;
                    }
                    break;

                case "owned-character":
                {
                    Character? roster = GetCharacterDoc(uid);
                    if (roster is null) break;
                    var charNames = TableReaderV2.Parse<CharacterTable>().ToDictionary(c => c.Id);
                    foreach (var ch in roster.Characters.OrderBy(c => c.Id))
                    {
                        charNames.TryGetValue((int)ch.Id, out var row);
                        string name = row is null ? $"Char #{ch.Id}" : (string.IsNullOrEmpty(row.TradeName) ? row.Name : $"{row.Name} · {row.TradeName}");
                        if (!Match(ch.Id, name, row?.EnName)) continue;
                        results.Add(new { id = ch.Id, name, hint = $"Lv.{ch.Level} · Q{ch.Quality}" });
                        if (results.Count >= maxResults) break;
                    }
                    break;
                }

                case "owned-equip":
                {
                    Character? roster = GetCharacterDoc(uid);
                    if (roster is null) break;
                    var eqNames = TableReaderV2.Parse<EquipTable>().ToDictionary(e => e.Id);
                    var charNames = TableReaderV2.Parse<CharacterTable>().ToDictionary(c => c.Id);
                    foreach (var eq in roster.Equips.OrderByDescending(e => e.CharacterId > 0).ThenBy(e => e.Id))
                    {
                        eqNames.TryGetValue((int)eq.TemplateId, out var row);
                        string eqName = row?.Name ?? $"Template #{eq.TemplateId}";
                        string wearer = eq.CharacterId > 0 && charNames.TryGetValue(eq.CharacterId, out var c)
                            ? (c.TradeName ?? c.Name)
                            : "Unequipped";
                        if (!Match(eq.Id, eqName, wearer)) continue;
                        results.Add(new { id = eq.Id, name = eqName, hint = $"Lv.{eq.Level} · {wearer}" });
                        if (results.Count >= maxResults) break;
                    }
                    break;
                }

                case "cub":
                    foreach (var row in TableReaderV2.Parse<PartnerTable>())
                    {
                        if (!Match(row.Id, row.Name, row.Desc)) continue;
                        results.Add(new { id = row.Id, name = row.Name ?? $"CUB #{row.Id}", hint = row.Desc ?? "" });
                        if (results.Count >= maxResults) break;
                    }
                    break;

                case "owned-cub":
                {
                    Character? roster = GetCharacterDoc(uid);
                    if (roster is null) break;
                    var pNames = TableReaderV2.Parse<PartnerTable>().ToDictionary(p => p.Id);
                    var charNames = TableReaderV2.Parse<CharacterTable>().ToDictionary(c => c.Id);
                    foreach (var p in roster.Partners.OrderByDescending(x => x.CharacterId > 0).ThenBy(x => x.Id))
                    {
                        pNames.TryGetValue((int)p.TemplateId, out var row);
                        string name = row?.Name ?? $"CUB #{p.TemplateId}";
                        string wearer = p.CharacterId > 0 && charNames.TryGetValue(p.CharacterId, out var c)
                            ? (c.TradeName ?? c.Name)
                            : "Idle";
                        if (!Match(p.Id, name, wearer)) continue;
                        results.Add(new { id = p.Id, name, hint = $"Lv.{p.Level} · {wearer}" });
                        if (results.Count >= maxResults) break;
                    }
                    break;
                }

                case "stage":
                    foreach (var row in TableReaderV2.Parse<StageTable>())
                    {
                        if (!Match(row.StageId, row.Name, row.Description)) continue;
                        results.Add(new { id = row.StageId, name = row.Name ?? $"Stage #{row.StageId}", hint = $"Lv.{row.RecommandLevel}" });
                        if (results.Count >= maxResults) break;
                    }
                    break;

                case "medal":
                    foreach (var row in TableReaderV2.Parse<MedalTable>())
                    {
                        if (!Match(row.Id, row.Name)) continue;
                        results.Add(new { id = row.Id, name = row.Name ?? $"Medal #{row.Id}", hint = "" });
                        if (results.Count >= maxResults) break;
                    }
                    break;

                case "nameplate":
                    foreach (var row in TableReaderV2.Parse<NameplateTable>())
                    {
                        string label = $"Nameplate #{row.Id}";
                        if (!Match(row.Id, label)) continue;
                        results.Add(new { id = row.Id, name = label, hint = $"Q{row.NameplateQuality}" });
                        if (results.Count >= maxResults) break;
                    }
                    break;

                case "emoji":
                    foreach (var row in TableReaderV2.Parse<EmojiTable>())
                    {
                        if (!Match(row.Id, row.Name, row.Description)) continue;
                        results.Add(new { id = row.Id, name = row.Name ?? $"Emoji #{row.Id}", hint = "" });
                        if (results.Count >= maxResults) break;
                    }
                    break;

                case "title":
                    foreach (var row in TableReaderV2.Parse<ScoreTitleTable>())
                    {
                        string label = $"Title #{row.Id}";
                        if (!Match(row.Id, label)) continue;
                        results.Add(new { id = row.Id, name = label, hint = $"Group {row.GroupId}" });
                        if (results.Count >= maxResults) break;
                    }
                    break;

                case "chatboard":
                    foreach (var row in TableReaderV2.Parse<ChatBoardTable>())
                    {
                        string label = $"ChatBoard #{row.Id}";
                        if (!Match(row.Id, label)) continue;
                        results.Add(new { id = row.Id, name = label, hint = "" });
                        if (results.Count >= maxResults) break;
                    }
                    break;

                case "portrait":
                    foreach (var row in TableReaderV2.Parse<HeadPortraitTable>())
                    {
                        if (!Match(row.Id, row.Name, row.Description)) continue;
                        results.Add(new { id = row.Id, name = row.Name ?? $"Portrait #{row.Id}", hint = "" });
                        if (results.Count >= maxResults) break;
                    }
                    break;

                case "furniture":
                    foreach (var row in TableReaderV2.Parse<FurnitureTable>())
                    {
                        if (!Match(row.Id, row.Name, row.Desc)) continue;
                        results.Add(new { id = row.Id, name = row.Name ?? $"Furniture #{row.Id}", hint = $"Q{row.Quality}" });
                        if (results.Count >= maxResults) break;
                    }
                    break;
            }
            return results;
        }

        private static Character? GetCharacterDoc(long uid)
        {
            if (uid <= 0) return null;
            return Server.Instance.SessionFromUID(uid)?.character
                ?? Character.collection.Find(c => c.Uid == uid).FirstOrDefault();
        }
    }
}

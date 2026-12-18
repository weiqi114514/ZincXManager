namespace ZincXManagerShared.Security.NetGuard;

/// <summary>校验并规范化 ISO 3166-1 地区名单。</summary>
public static class AreaList
{
    /// <summary>缺少配置时使用的地区码。</summary>
    public const string DefaultCode = "CN";

    private static readonly HashSet<string> OfficialCodes = new((
        "AD AE AF AG AI AL AM AO AQ AR AS AT AU AW AX AZ " +
        "BA BB BD BE BF BG BH BI BJ BL BM BN BO BQ BR BS BT BV BW BY BZ " +
        "CA CC CD CF CG CH CI CK CL CM CN CO CR CU CV CW CX CY CZ " +
        "DE DJ DK DM DO DZ EC EE EG EH ER ES ET FI FJ FK FM FO FR " +
        "GA GB GD GE GF GG GH GI GL GM GN GP GQ GR GS GT GU GW GY " +
        "HK HM HN HR HT HU ID IE IL IM IN IO IQ IR IS IT JE JM JO JP " +
        "KE KG KH KI KM KN KP KR KW KY KZ LA LB LC LI LK LR LS LT LU LV LY " +
        "MA MC MD ME MF MG MH MK ML MM MN MO MP MQ MR MS MT MU MV MW MX MY MZ " +
        "NA NC NE NF NG NI NL NO NP NR NU NZ OM PA PE PF PG PH PK PL PM PN PR PS PT PW PY " +
        "QA RE RO RS RU RW SA SB SC SD SE SG SH SI SJ SK SL SM SN SO SR SS ST SV SX SY SZ " +
        "TC TD TF TG TH TJ TK TL TM TN TO TR TT TV TW TZ UA UG UM US UY UZ " +
        "VA VC VE VG VI VN VU WF WS YE YT ZA ZM ZW").Split(' '), StringComparer.OrdinalIgnoreCase);

    /// <summary>按原顺序输出去重后的官方地区码。</summary>
    public static bool TryParse(string? raw, out IReadOnlyList<string> areas, out string error)
    {
        areas = Array.Empty<string>();
        var codes = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var part in (raw ?? "").Split(','))
        {
            var code = part.Trim();
            if (code.Length == 0)
            {
                error = "地区名单含空项，填入地区码后重试。";
                return false;
            }
            if (!IsOfficial(code))
            {
                error = "地区码无效，使用 ISO 官方二字母码。";
                return false;
            }
            var normalized = code.ToUpperInvariant();
            if (seen.Add(normalized)) codes.Add(normalized);
        }
        areas = codes.AsReadOnly();
        error = "";
        return true;
    }

    /// <summary>检查地区码是否由 ISO 3166-1 正式分配。</summary>
    public static bool IsOfficial(string code) => code is { Length: 2 }
        && char.IsAsciiLetter(code[0]) && char.IsAsciiLetter(code[1]) && OfficialCodes.Contains(code);
}

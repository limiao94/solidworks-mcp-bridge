using ModelContextProtocol.Server;
using System.ComponentModel;
using System.Text;
using System.Text.RegularExpressions;

/// <summary>
/// _api-docs 本地官方 API 文档查询工具。
/// 让 agent 在写宏/插件时直接查本地官方文档（signature/参数/返回值/Remarks），不用凭记忆猜。
/// 文件命名规则：SolidWorks.Interop.sldworks~SolidWorks.Interop.sldworks.I{接口}~{成员}.html
/// </summary>
[McpServerToolType]
public static class ApiDocsTools
{
    private static readonly string DocsRoot = ResolveDocsRoot();
    private static readonly Regex IdentifierPattern = new(@"^[A-Za-z_][A-Za-z0-9_]*$", RegexOptions.Compiled);

    /// <summary>文件名缓存：17k+ HTML 只枚举一次，避免每次关键词搜索都扫盘。</summary>
    private static readonly Lazy<string[]> AllHtmlFiles = new(() =>
    {
        if (!Directory.Exists(DocsRoot)) return [];
        return Directory.GetFiles(DocsRoot, "*.html")
            .Select(f => Path.GetFileName(f))
            .Where(n => !string.IsNullOrEmpty(n))
            .Select(n => n!)
            .ToArray();
    });

    [McpServerTool, Description("查询本地官方 API 文档（_api-docs）。三种用法：①传 interfaceName+memberName 查具体方法签名；②只传 interfaceName 列该接口的所有方法；③传 keyword 模糊搜索文档文件名。返回 .NET 签名、参数、返回值、Remarks 的纯文本")]
    public static string LookupApi(
        [Description("接口名，如 IFeatureManager 或 FeatureManager（自动补 I 前缀）")] string? interfaceName = "",
        [Description("方法/属性名，如 FeatureExtrusion2；留空则列出该接口全部成员")] string? memberName = "",
        [Description("模糊搜索关键词，在文档文件名中匹配；填了则忽略前两个参数")] string? keyword = "")
    {
        try
        {
            if (!string.IsNullOrEmpty(keyword))
                return SearchByKeyword(keyword.Trim());

            if (string.IsNullOrEmpty(interfaceName))
                return "用法: lookup_api(interfaceName=\"IFeatureManager\", memberName=\"FeatureExtrusion2\") 查方法\n"
                     + "      lookup_api(interfaceName=\"IFeatureManager\") 列接口方法\n"
                     + "      lookup_api(keyword=\"RunMacro\") 模糊搜索";

            if (!Directory.Exists(DocsRoot))
                return $"API 文档目录不存在: {DocsRoot}。请确认仓库根目录存在 _api-docs，或设置环境变量 SW_API_DOCS 指向 _api-docs（或其中的 sldworksapi 目录）。";

            string rawIface = interfaceName.Trim();
            if (!IdentifierPattern.IsMatch(rawIface))
                return $"接口名不合法: {rawIface}（只应包含字母、数字、下划线）";

            string iface = NormalizeInterface(rawIface);
            string ifaceFile = $"SolidWorks.Interop.sldworks~SolidWorks.Interop.sldworks.{iface}.html";

            if (string.IsNullOrEmpty(memberName))
                return ListInterfaceMethods(iface, ifaceFile);

            string member = memberName.Trim();
            if (!IdentifierPattern.IsMatch(member))
                return $"成员名不合法: {member}（只应包含字母、数字、下划线）";

            string memberFile = $"SolidWorks.Interop.sldworks~SolidWorks.Interop.sldworks.{iface}~{member}.html";
            string path = Path.Combine(DocsRoot, memberFile);

            if (!File.Exists(path))
            {
                // 方法名大小写不敏感时，模糊匹配文件名
                var candidates = Directory.GetFiles(DocsRoot, $"*{iface}~{member}*.html")
                    .Where(f => !f.Contains("_members") && !f.Contains("_methods") && !f.Contains("_properties"))
                    .ToArray();
                if (candidates.Length == 0)
                    return $"未找到 {iface}.{member} 的文档。试试 lookup_api(keyword=\"{member}\") 搜索。";
                path = candidates[0];
            }
            return ExtractMemberDoc(path, iface, member);
        }
        catch (Exception ex)
        {
            return $"查询失败: {ex.GetType().Name}: {ex.Message}";
        }
    }

    /// <summary>接口名归一化：自动补 I 前缀（也容忍小写 i 开头的输入）。</summary>
    private static string NormalizeInterface(string iface)
    {
        if (iface.Length > 1 && iface[0] == 'i' && char.IsUpper(iface[1]))
            return "I" + iface[1..];
        return iface.StartsWith("I", StringComparison.Ordinal) ? iface : "I" + iface;
    }

    /// <summary>关键词模糊搜索文档文件名（限 sldworksapi 主 API 目录）。</summary>
    private static string SearchByKeyword(string keyword)
    {
        if (!Directory.Exists(DocsRoot))
            return $"文档目录不存在: {DocsRoot}。请确认仓库根目录存在 _api-docs，或设置环境变量 SW_API_DOCS。";

        // 文件名含关键词（排除 namespace 噪音）
        var matches = AllHtmlFiles.Value
            .Where(f => f.Contains(keyword, StringComparison.OrdinalIgnoreCase))
            .Where(f => !f.Contains("namespace", StringComparison.OrdinalIgnoreCase))
            .ToArray();

        if (matches.Length == 0)
            return $"未找到含 '{keyword}' 的文档文件。";

        const int MaxShown = 30;
        var sb = new StringBuilder();
        sb.AppendLine($"找到 {matches.Length} 个匹配文件{(matches.Length > MaxShown ? $"（仅显示前 {MaxShown} 个）" : "")}:");
        foreach (var h in matches.Take(MaxShown))
            sb.AppendLine($"  {h}");
        sb.AppendLine("提示: 文件名含 '~' 的是具体成员文档。用 lookup_api 传 interfaceName+memberName 查看详情。");
        return sb.ToString();
    }

    /// <summary>列出接口的所有成员（读 _members 页的 Public Methods/Properties 表）。</summary>
    private static string ListInterfaceMethods(string iface, string ifaceFile)
    {
        // 成员列表在 _members 页（接口总览页是导航页，不含成员表）
        string membersPath = Path.Combine(DocsRoot, ifaceFile.Replace(".html", "_members.html"));
        if (!File.Exists(membersPath))
            return $"未找到接口 {iface} 的成员文档。试试 lookup_api(keyword=\"{iface}\")。";

        string html = File.ReadAllText(membersPath, Encoding.UTF8);
        var sb = new StringBuilder();
        sb.AppendLine($"接口 {iface} 成员（来自 _members 页）:");

        foreach (string section in new[] { "publicPropertiesSection", "publicMethodsSection" })
        {
            string label = section.Contains("Properties") ? "属性 (Properties):" : "方法 (Methods):";
            var m = Regex.Match(html, $"id=\"{section}\"[^>]*>(.*?)</div>", RegexOptions.Singleline);
            if (!m.Success) continue;

            // 文档中 CLASS=MembersLinkCell（无引号、大写），用宽松匹配
            var names = Regex.Matches(m.Groups[1].Value, @"CLASS\s*=\s*MembersLinkCell[^>]*>\s*<A HREF=""[^""]*\.html"">([^<]+)</A>", RegexOptions.IgnoreCase)
                .Select(x => x.Groups[1].Value)
                .Distinct()
                .ToArray();
            if (names.Length == 0) continue;

            sb.AppendLine();
            sb.AppendLine(label);
            sb.AppendLine(string.Join(", ", names));
        }

        sb.AppendLine();
        sb.AppendLine($"用法: lookup_api(interfaceName=\"{iface}\", memberName=\"<成员>\") 查看具体签名");
        return sb.ToString();
    }

    /// <summary>提取单个成员文档的关键信息。</summary>
    private static string ExtractMemberDoc(string path, string iface, string member)
    {
        string html = File.ReadAllText(path, Encoding.UTF8);
        var sb = new StringBuilder();
        sb.AppendLine($"=== {iface}.{member} ===");
        sb.AppendLine($"文件: {Path.GetFileName(path)}");
        sb.AppendLine();

        // --- C# 签名（id=Syntax_CS 后第一个 <pre>）---
        var csMatch = Regex.Match(html, @"id=Syntax_CS.*?<pre>(.*?)</pre>", RegexOptions.Singleline);
        if (csMatch.Success)
        {
            sb.AppendLine("[C# 签名]");
            sb.AppendLine(StripHtml(csMatch.Groups[1].Value).Trim());
            sb.AppendLine();
        }

        // --- VB 声明签名（id=Syntax_VB 后第一个 <pre>）---
        var vbMatch = Regex.Match(html, @"id=Syntax_VB\b.*?<pre>(.*?)</pre>", RegexOptions.Singleline);
        if (vbMatch.Success)
        {
            sb.AppendLine("[VB 声明]");
            sb.AppendLine(StripHtml(vbMatch.Groups[1].Value).Trim());
            sb.AppendLine();
        }

        // --- 参数表（Parameters 标题后的 <DT><I>..</I></DT><DD>..</DD> 对）---
        var paramRegion = ExtractRegion(html, "Parameters", "Return Value");
        if (!string.IsNullOrEmpty(paramRegion))
        {
            var paramMatches = Regex.Matches(paramRegion, @"<DT><I>([^<]+)</I></DT>\s*<DD>(.*?)</DD>", RegexOptions.Singleline);
            if (paramMatches.Count > 0)
            {
                sb.AppendLine("[参数]");
                foreach (Match pm in paramMatches)
                {
                    string pname = pm.Groups[1].Value.Trim();
                    string pdesc = StripHtml(pm.Groups[2].Value).Trim();
                    sb.AppendLine($"  {pname}: {pdesc}");
                }
                sb.AppendLine();
            }
        }

        // --- 返回值（Return Value 标题后）---
        var retRegion = ExtractRegion(html, "Return Value", "Remarks");
        if (!string.IsNullOrEmpty(retRegion))
        {
            string ret = StripHtml(retRegion).Trim();
            if (!string.IsNullOrEmpty(ret))
            {
                sb.AppendLine("[返回值]");
                sb.AppendLine("  " + ret);
                sb.AppendLine();
            }
        }

        // --- Remarks（remarksSection div 内）---
        var remarksMatch = Regex.Match(html, @"id=""remarksSection""[^>]*>(.*?)(?:<a name=""|</div>\s*<a name=""|id=""seealso)", RegexOptions.Singleline);
        if (remarksMatch.Success)
        {
            string remarks = StripHtml(remarksMatch.Groups[1].Value).Trim();
            if (!string.IsNullOrEmpty(remarks))
            {
                sb.AppendLine("[Remarks]");
                sb.AppendLine(remarks);
            }
        }
        return sb.ToString();
    }

    /// <summary>截取两个标题之间的区域。</summary>
    private static string ExtractRegion(string html, string startTitle, string endTitle)
    {
        int start = html.IndexOf($">{startTitle}<", StringComparison.OrdinalIgnoreCase);
        if (start < 0) start = html.IndexOf(startTitle, StringComparison.OrdinalIgnoreCase);
        if (start < 0) return "";
        int end = html.IndexOf(endTitle, start, StringComparison.OrdinalIgnoreCase);
        if (end < 0) end = html.Length;
        return html.Substring(start, end - start);
    }

    /// <summary>去除 HTML 标签（保留换行），转义实体。</summary>
    private static string StripHtml(string html)
    {
        // 块级标签 → 换行
        string s = Regex.Replace(html, @"</?(?:P|DIV|TR|BR|LI|DT|DD|H\d)[^>]*>", "\n", RegexOptions.IgnoreCase);
        s = Regex.Replace(s, @"<[^>]+>", "");   // 其余标签
        s = Regex.Replace(s, @"\r", "");
        s = Regex.Replace(s, @"\n{3,}", "\n\n"); // 压缩空行
        s = System.Net.WebUtility.HtmlDecode(s).Replace('\u00A0', ' ');
        return s.Trim();
    }

    /// <summary>
    /// 定位 _api-docs/sldworksapi：①环境变量 SW_API_DOCS；②从程序目录逐级向上找；
    /// ③兼容旧的"向上 4 层"路径（Debug 输出目录 → 仓库根）。
    /// </summary>
    private static string ResolveDocsRoot()
    {
        string? env = Environment.GetEnvironmentVariable("SW_API_DOCS");
        if (!string.IsNullOrWhiteSpace(env))
        {
            string p = Path.GetFullPath(env.Trim().Trim('"'));
            string nested = Path.Combine(p, "sldworksapi");
            if (Directory.Exists(nested)) return nested;
            if (Directory.Exists(p)) return p;
        }

        for (DirectoryInfo? dir = new(AppContext.BaseDirectory); dir != null; dir = dir.Parent)
        {
            string candidate = Path.Combine(dir.FullName, "_api-docs", "sldworksapi");
            if (Directory.Exists(candidate)) return candidate;
        }

        return Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "_api-docs", "sldworksapi"));
    }
}

namespace SteamLuaManager.Models;

public class DepotKeyInfo
{
    public int DepotId { get; set; }
    public string Key { get; set; } = string.Empty;
    public bool IsMatched { get; set; }
    public string ManifestId { get; set; } = string.Empty;
}

public class DepotQueryResult
{
    public int AppId { get; set; }
    public string AppName { get; set; } = string.Empty;
    public List<DepotKeyInfo> GameDepots { get; set; } = new();
    public List<int> DlcAppIds { get; set; } = new();
    public string? AppToken { get; set; }

    // Steam 商店 DLC 补充失败的原因；为空表示没走到这条路或补充成功
    public string? StoreDlcError { get; set; }

    // 走的是查询接口连接失败后的 Steam 协议兜底：入库日志据此提示用户
    public bool UsedSteamKitFallback { get; set; }
}

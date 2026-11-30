using System;
using System.Diagnostics;
using System.IO;
using System.Linq;

namespace FileDockDemo;

public sealed class ApplicationEntry
{
    public string Id {get;set;}=Guid.NewGuid().ToString("N");
    public string DisplayName {get;set;}="";
    public string Path {get;set;}="";
    public string AppId {get;set;}="";
    public bool Pinned {get;set;}=true;
    public string Arguments {get;set;}="";
    public string WorkingDirectory {get;set;}="";
    internal bool IsShellApp=>string.IsNullOrWhiteSpace(Path)&&!string.IsNullOrWhiteSpace(AppId);
    internal ApplicationEntry Copy()=>(ApplicationEntry)MemberwiseClone();
    internal static bool Supported(string path)=>System.IO.Path.GetExtension(path).ToLowerInvariant() is ".exe" or ".lnk";
    internal static bool IsValidAppId(string? appId)=>!string.IsNullOrWhiteSpace(appId)&&!appId.Any(c=>char.IsControl(c)||c=='"');
    internal bool IsValid()=>(!string.IsNullOrWhiteSpace(Path)&&Supported(Path))||(string.IsNullOrEmpty(Path)&&IsValidAppId(AppId));
    internal static ProcessStartInfo BuildAppsFolderStartInfo(string appId)
    {
        if(!IsValidAppId(appId))throw new InvalidOperationException("应用标识无效，无法启动。");
        return new ProcessStartInfo("explorer.exe",$"shell:AppsFolder\\{appId}"){UseShellExecute=true};
    }
    internal ProcessStartInfo BuildStartInfo()
    {
        if(IsShellApp)return BuildAppsFolderStartInfo(AppId);
        if(!Supported(Path)||!File.Exists(Path))throw new FileNotFoundException("应用入口已失效，请重新定位程序。",Path);
        var start=new ProcessStartInfo(Path){UseShellExecute=true};
        // The shell must process a shortcut unchanged, including its own arguments/work directory.
        if(System.IO.Path.GetExtension(Path).Equals(".exe",StringComparison.OrdinalIgnoreCase))
        {
            start.Arguments=Arguments;
            if(!string.IsNullOrWhiteSpace(WorkingDirectory))
            {if(!Directory.Exists(WorkingDirectory))throw new DirectoryNotFoundException("工作目录不存在，请编辑应用入口。");start.WorkingDirectory=WorkingDirectory;}
            else start.WorkingDirectory=System.IO.Path.GetDirectoryName(Path)!;
        }
        return start;
    }
    internal void Launch(){using var process=Process.Start(BuildStartInfo());}
}

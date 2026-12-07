using FileDockDemo.Features.ControlCenter;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading.Tasks;

namespace FileDockDemo;

public partial class MainWindow
{
    private ControlCenterView? _controlCenter;
    private AudioController? _audioController;
    private BrightnessController? _brightnessController;
    private PowerController? _powerController;
    private HardwareController? _hardwareController;
    internal AudioController? AudioControllerService => _audioController;
    internal BrightnessController? BrightnessControllerService => _brightnessController;
    internal PowerController? PowerControllerService => _powerController;
    internal HardwareController? HardwareControllerService => _hardwareController;
    private bool _controlCenterInitialized;
    private Task _controlPreferenceSave=Task.CompletedTask;
    private void InitializeControlCenter()
    {
        if (!App.IsSelfTest && State.Dock.Enabled) return;
        EnsureControlCenterInitialized();
    }
    internal void EnsureControlCenterInitialized()
    {
        if (_controlCenterInitialized || _quitting) return;
        _controlCenterInitialized = true;
        var audio=_audioController=new AudioController(()=>new CoreAudioBackend(),Dispatcher);
        var brightness=_brightnessController=new BrightnessController(()=>new WindowsBrightnessBackend(!App.IsSelfTest),Dispatcher);
        var power=_powerController=new PowerController(()=>new WindowsPowerBackend(!App.IsSelfTest),Dispatcher);
        var hardware=_hardwareController=new HardwareController(()=>new WindowsHardwareBackend(!App.IsSelfTest),Dispatcher);
        _controlCenter=new ControlCenterView(audio,brightness,power,State.PreferredBrightnessDisplayId,id=>{
            var task=SavePreferredBrightnessAsync(id);TrackControlPreferenceSave(task);return task;
        },()=>{using var settings=Process.Start(new ProcessStartInfo("ms-settings:powersleep"){UseShellExecute=true});},wireless:true,nativeWireless:!App.IsSelfTest,hardware:hardware,
            getHardwarePresets:()=>State.HardwarePresets,
            saveHardwarePresets:presets=>{var task=SaveHardwarePresetsAsync(presets);TrackControlPreferenceSave(task);return task;});ControlSection.Content=_controlCenter;
        Activated+=(_,_)=>_controlCenter?.RefreshWireless();
    }
    private void TrackControlPreferenceSave(Task task)=>
        _controlPreferenceSave=_controlPreferenceSave.IsCompleted?task:Task.WhenAll(_controlPreferenceSave,task);
    internal Task<bool> SavePreferredBrightnessAsync(string? id)=>_exitSaving?Task.FromResult(false):_saves.CommitAsync(s=>s.PreferredBrightnessDisplayId=id,s=>State.PreferredBrightnessDisplayId=s.PreferredBrightnessDisplayId);
    internal Task<bool> SaveHardwarePresetsAsync(IReadOnlyList<HardwarePerformancePreset> presets)=>
        _exitSaving?Task.FromResult(false):_saves.CommitAsync(s=>s.HardwarePresets=presets.Select(p=>p.Copy()).ToList(),s=>State.HardwarePresets=s.HardwarePresets);
}

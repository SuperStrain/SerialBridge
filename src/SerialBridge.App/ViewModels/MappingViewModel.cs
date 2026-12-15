using System.Collections.ObjectModel;
using System.IO;
using System.Windows;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using SerialBridge.App.Services;
using SerialBridge.App.Views;
using SerialBridge.Core.Bridge;
using SerialBridge.Core.Capture;
using SerialBridge.Core.Logging;
using SerialBridge.Core.Management;
using SerialBridge.Core.Models;
using SerialBridge.Core.Serial;

namespace SerialBridge.App.ViewModels;

/// <summary>一条映射的 UI 包装：订阅运行时事件并转换成可绑定属性。</summary>
public partial class MappingViewModel : ObservableObject
{
    public MappingRuntime Runtime { get; }

    private readonly SynchronizationContext? _ui = SynchronizationContext.Current;

    public MappingViewModel(MappingRuntime runtime)
    {
        Runtime = runtime;
        runtime.StatusChanged += OnStatusChanged;
        Update();
    }

    public MappingConfig Config => Runtime.Config;

    // ---------- 可绑定状态 ----------

    [ObservableProperty] private string _name = "";
    [ObservableProperty] private string _portName = "";
    [ObservableProperty] private string _serialSummary = "";
    [ObservableProperty] private string _serialParams = "";
    [ObservableProperty] private string _listenAddress = "";
    [ObservableProperty] private string _listenScopeText = "";
    [ObservableProperty] private bool _isSelected;
    [ObservableProperty] private string _accessAddress = "";
    [ObservableProperty] private string _localAddress = "";
    [ObservableProperty] private string _captureStatusText = "";
    [ObservableProperty] private bool _hasCaptureStatus;
    [ObservableProperty] private string _stateText = "已停止";
    [ObservableProperty] private string _serialStateText = "";
    [ObservableProperty] private string _stateBrush = "GrayBrush";
    [ObservableProperty] private string _stateIcon = "\uE946";
    [ObservableProperty] private int _clientCount;
    [ObservableProperty] private string _clientsButtonText = "客户端 0";
    [ObservableProperty] private long _rxBytes;
    [ObservableProperty] private long _txBytes;
    [ObservableProperty] private bool _isRunning;
    [ObservableProperty] private bool _hasFault;
    [ObservableProperty] private string _faultMessage = "";
    [ObservableProperty] private string _modeText = "单客户端";

    private void OnStatusChanged(MappingRuntime _) => _ui?.Post(_ => Update(), null);

    public void Update()
    {
        var rt = Runtime;
        var status = rt.GetStatus();

        Name = Config.Name;
        PortName = Config.PortName;
        SerialSummary = Config.SerialSummary;
        // SerialSummary 形如 "COM8 @ 115200 8N1"，表格里把端口名与串口参数分行展示
        var splitAt = SerialSummary.IndexOf(" @ ", StringComparison.Ordinal);
        SerialParams = splitAt >= 0 ? SerialSummary[(splitAt + 3)..] : "";
        ListenAddress = $"{Config.ListenIp}:{Config.ListenPort}";
        ListenScopeText = Config.ListenIp == "0.0.0.0" ? "监听所有网卡" : $"监听 {Config.ListenIp}";
        AccessAddress = rt.AccessAddress;
        LocalAddress = $"127.0.0.1:{Config.ListenPort}";
        UpdateCaptureStatus();
        ClientCount = status.ClientCount;
        ClientsButtonText = $"👥 客户端 {status.ClientCount}";
        RxBytes = status.SerialRxBytes;
        TxBytes = status.SerialTxBytes;
        ModeText = Config.ClientMode == ClientMode.Single
            ? "单客户端"
            : $"多客户端 ≤{Config.MaxClients}";

        IsRunning = status.State is MappingState.Running or MappingState.Starting;

        switch (status.State, status.SerialState)
        {
            case (MappingState.Faulted, _):
                SetBadge("启动失败", "DangerBrush", "\uEA39", fault: true);
                break;
            case (MappingState.Stopped, _):
                SetBadge("已停止", "GrayBrush", "\uE946", fault: false);
                break;
            case (MappingState.Starting, _):
                SetBadge("启动中…", "CautionBrush", "\uF16A", fault: false);
                break;
            case (_, SerialState.Open):
                SetBadge("运行中", "SuccessBrush", "\uE73E", fault: false);
                break;
            case (_, SerialState.Opening):
                SetBadge("串口打开中…", "CautionBrush", "\uF16A", fault: false);
                break;
            case (_, SerialState.ReconnectWaiting):
                SetBadge("串口重连中", "CautionBrush", "\uF16A", fault: false);
                break;
            case (_, SerialState.Faulted):
                SetBadge("串口异常", "DangerBrush", "\uEA39", fault: true);
                break;
            default:
                SetBadge("运行中", "CautionBrush", "\uF16A", fault: false);
                break;
        }

        // TCP 在听但串口不可用时，给出串口侧的补充说明
        FaultMessage = status.State switch
        {
            MappingState.Faulted => rt.FaultMessage ?? "启动失败",
            _ => status.SerialState switch
            {
                SerialState.Faulted => status.SerialMessage ?? "串口异常",
                _ => "",
            },
        };

        SerialStateText = status.SerialState switch
        {
            SerialState.Open => "串口已连接",
            SerialState.Opening => "串口打开中",
            SerialState.ReconnectWaiting => status.SerialMessage ?? "重连中",
            SerialState.Faulted => status.SerialMessage ?? "串口异常",
            _ => "串口未连接",
        };
    }

    private void UpdateCaptureStatus()
    {
        var cap = Runtime.Capture;
        HasCaptureStatus = cap is not null;
        if (cap is null)
        {
            CaptureStatusText = "";
            return;
        }
        CaptureStatusText = cap.State switch
        {
            Core.Capture.CaptureState.Recording => $"● 记录中 {System.IO.Path.GetFileName(cap.CurrentFile ?? "")}",
            Core.Capture.CaptureState.DiskShortage => "⚠ 日志暂停：磁盘空间不足",
            _ => $"⚠ 日志暂停：{cap.StateReason}",
        };
    }

    private void SetBadge(string text, string brush, string icon, bool fault)
    {
        StateText = text;
        StateBrush = brush;
        StateIcon = icon;
        HasFault = fault;
    }

    // ---------- 操作 ----------

    [RelayCommand]
    private async Task ToggleRunAsync()
    {
        if (Runtime.IsRunning)
        {
            await Runtime.StopAsync();
        }
        else
        {
            var error = await AppServices.Manager.StartMappingAsync(Runtime);
            if (error is not null)
            {
                FaultMessage = error;
                LogX.Warn($"映射「{Config.Name}」启动失败：{error}");
            }
        }
        Update();
        AppServices.SaveSettingsSafe();
    }

    [RelayCommand]
    private void OpenMonitor() => MonitorWindow.OpenFor(Runtime);

    [RelayCommand]
    private void OpenClients() => ClientsWindow.OpenFor(Runtime);

    [RelayCommand]
    private void OpenTerminal() => TerminalWindow.OpenFor(Runtime);

    [RelayCommand]
    private void OpenCaptureFolder() => ReplayWindow.OpenFor(Runtime);

    [RelayCommand]
    private void Edit() => MainViewModel.RequestEdit?.Invoke(this);

    [RelayCommand]
    private async Task DeleteAsync()
    {
        var result = MessageBox.Show(
            $"确定删除映射「{Config.Name}」吗？\n（运行中的串口与监听端口将立即释放，客户端连接历史将永久删除）\n\n" +
            "是：删除映射并同时删除该映射的历史日志\n" +
            "否：仅删除映射，保留历史日志（默认）\n" +
            "取消：不删除",
            "删除映射", MessageBoxButton.YesNoCancel, MessageBoxImage.Question,
            MessageBoxResult.No);
        if (result == MessageBoxResult.Cancel) return;
        ReplayWindow.CloseFor(Config.Id);   // 先关闭回溯窗口，释放只读文件句柄
        try
        {
            await AppServices.Manager.RemoveMappingAsync(Runtime);
            var dir = Config.DataLog.ReplayDirectory(Config.Id);
            if (result == MessageBoxResult.Yes)
            {
                if (Directory.Exists(dir))
                {
                    try
                    {
                        Directory.Delete(dir, recursive: true);
                        LogX.Info($"已删除映射历史日志：{dir}");
                    }
                    catch (Exception ex)
                    {
                        LogX.Warn($"历史日志删除失败（已保留）：{ex.Message}");
                        MessageBox.Show($"历史日志删除失败，已保留：{ex.Message}", "删除映射",
                            MessageBoxButton.OK, MessageBoxImage.Warning);
                    }
                }
            }
            else if (result == MessageBoxResult.No)
            {
                // 用户明确选择保留：写入显式保留标记，使该目录永久豁免孤儿清扫
                //（否则映射 GUID 移出配置后，7 天宽限期一过历史仍会被自动清理）。
                if (Directory.Exists(dir))
                {
                    try
                    {
                        File.WriteAllText(Path.Combine(dir, ReplaySegmentStore.RetainedMarkFile),
                            System.Text.Json.JsonSerializer.Serialize(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()));
                        LogX.Info($"映射「{Config.Name}」历史日志已显式保留：{dir}");
                    }
                    catch (Exception ex)
                    {
                        LogX.Warn($"保留标记写入失败（不影响历史数据）：{ex.Message}");
                    }
                }
            }
            AppServices.SaveSettings();
        }
        catch (Exception ex)
        {
            MessageBox.Show($"删除映射失败：{ex.Message}", "删除失败",
                MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    public static string FormatBytes(long bytes) => bytes switch
    {
        >= 1L << 30 => $"{bytes / (double)(1L << 30):F2} GB",
        >= 1L << 20 => $"{bytes / (double)(1L << 20):F2} MB",
        >= 1L << 10 => $"{bytes / (double)(1L << 10):F1} KB",
        _ => $"{bytes} B",
    };
}

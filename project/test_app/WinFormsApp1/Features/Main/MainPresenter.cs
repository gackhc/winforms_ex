using WinFormsApp1.Communication;
using WinFormsApp1.Communication.Protocol;
using WinFormsApp1.Logging;
using WinFormsApp1.Models;
using WinFormsApp1.Services;

namespace WinFormsApp1.Features.Main;

internal interface IMainView
{
    void SetRunning(bool running);
    void Display(DeviceMessage message);
    void DisplayQueue(QueueStatus status);
    void ShowError(string text);
    void SetEndpoints(DeviceLink[] links);
    void SetTargets(string[] devices);
    void ShowControl(string text, bool success);
}

internal sealed class MainPresenter(IMainView view, ConfigurationService configuration, DeviceManager devices)
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    private string? _error;

    public string? LoadSettings()
    {
        try { return configuration.Load(); }
        catch (Exception e) { ShowFailure(e); return null; }
    }

    public DeviceLink[] Links => configuration.Links;

    public async Task SaveDevicesAsync(DeviceLink[] original, DeviceLink[] edited)
    {
        await _gate.WaitAsync();
        try
        {
            var update = await configuration.EditAsync(original, edited);
            await ApplyAsync(update, devices.Running);
            if (update.Conflict) view.ShowError("DB 설정이 변경되어 저장하지 않았습니다. 목록을 다시 확인하세요.");
        }
        catch (Exception e) { ShowFailure(e); }
        finally { _gate.Release(); }
    }

    private void ShowFailure(Exception e)
    {
        if (_error != e.Message) AppLog.Tag("CONFIG").Error(e, "통신 설정 적용 실패");
        _error = e.Message;
        view.ShowError("통신 설정 적용 실패 · " + e.Message);
    }

    public async Task StartAsync(DeviceEntry? selection = null, bool disconnect = false)
    {
        await _gate.WaitAsync();
        try
        {
            var update = await configuration.CheckAsync(force: false);
            if (update != null) await ApplyAsync(update, devices.Running);
            if (selection != null && (!Links.Contains(selection.Link) || selection.Link.Name == "COM?"))
            {
                view.ShowError("장비 설정과 포트를 확인하고 다시 선택하세요.");
                return;
            }
            var links = devices.SelectLinks(Links, selection, connectAll: selection == null, disconnect: disconnect);
            await ConfigureAsync(links);
            if (Links.Any(l => l.Name == "COM?")) view.ShowError("포트 미지정 장비는 연결하지 않았습니다.");
        }
        catch (Exception e) { ShowFailure(e); }
        finally { _gate.Release(); }
    }

    private async Task ConfigureAsync(DeviceLink[] links)
    {
        DisplayPending(await devices.ConfigureAsync(links));
        view.SetTargets(devices.Targets);
        view.SetRunning(devices.Running);
    }

    public async Task ReloadAsync()
    {
        if (!_gate.Wait(0)) return;
        try
        {
            var update = await configuration.CheckAsync(force: _error != null);
            if (update == null) return;
            await ApplyAsync(update, devices.Running);
            AppLog.Tag("CONFIG").Information("DB 통신 설정 반영 · 연결 그룹 {Count}개", update.Links.Length);
        }
        catch (Exception e) { ShowFailure(e); }
        finally { _gate.Release(); }
    }

    private async Task ApplyAsync(ConfigurationUpdate update, bool connect)
    {
        if (connect) await ConfigureAsync(devices.SelectLinks(update.Links));
        configuration.Accept(update);
        _error = null;
        view.SetEndpoints(update.Links);
        if (update.NeedsPort) view.ShowError("장비를 더블클릭해 현재 PC의 COM 포트를 지정하세요.");
    }

    public void Send(string device, Command command)
    {
        var result = devices.Send(device, command);
        view.ShowControl(result.Notice, result.Accepted);
    }

    public void Refresh()
    {
        view.DisplayQueue(devices.Drain(view.Display));
        if (!_gate.Wait(0)) return;
        try
        {
            if (!devices.RemoveFinished()) return;
            view.SetTargets(devices.Targets);
            if (!devices.Running) view.SetRunning(false);
            view.ShowError("연결이 종료되었습니다. 장비를 선택해 다시 연결하세요.");
        }
        finally { _gate.Release(); }
    }

    private void DisplayPending(PendingMessages? pending)
    {
        if (pending == null) return;
        foreach (var message in pending.Messages) view.Display(message);
        view.DisplayQueue(pending.Status);
    }

    public async Task StopAsync()
    {
        await _gate.WaitAsync();
        try
        {
            if (!devices.Running) return;
            DisplayPending(await devices.StopAsync());
            view.SetTargets([]);
            view.SetRunning(false);
        }
        finally { _gate.Release(); }
    }
}

using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Routing;
using Microsoft.JSInterop;
using MiniMcp.Configuration;

namespace MiniMcp.Web.Components.Pages;

/// <summary>Edits one revision of a v3 settings file in the current tab.</summary>
public partial class Settings
{
    [Inject] private IJSRuntime JS { get; set; } = null!;
    [SupplyParameterFromQuery(Name = "section")] private string? Section { get; set; }
    private ElementReference _portInput;
    private ElementReference _authInput;
    private ElementReference _tunnelInput;
    private ElementReference _recoveryInput;
    private ElementReference _bashInput;
    private string? _focusedSection;
    private string _path = "";
    private SettingsDocument? _document;
    private SettingsFields _fields = new();
    private SettingsFields? _baseline;
    private SettingsFields? _checkedFields;
    private RunTarget? _checkedTarget;
    private string? _export;
    private string? _message;
    private long _openedVersion;
    private bool _busy;

    private bool Dirty => _baseline is not null && !_fields.Matches(_baseline);

    /// <inheritdoc/>
    protected override async Task OnAfterRenderAsync(bool firstRender)
    {
        if (_document is null || _focusedSection == Section)
            return;
        _focusedSection = Section;
        ElementReference? input = Section switch
        {
            "network" => _portInput,
            "auth" => _authInput,
            "tunnel" => _fields.Mode == "CloudflareAccess" ? _tunnelInput : _authInput,
            "recovery" => _recoveryInput,
            "deps" => _bashInput,
            _ => null
        };
        try
        {
            if (input is { } element)
                await element.FocusAsync();
        }
        catch (JSDisconnectedException) { }
    }

    /// <inheritdoc/>
    protected override async Task OnInitializedAsync()
    {
        _path = Controller.SelectedFile;
        await LoadAsync(_path);
    }

    private async Task BeforeNavigationAsync(LocationChangingContext context)
    {
        if (!await MayDiscardAsync())
            context.PreventNavigation();
    }

    private async Task OpenAsync()
    {
        if (await MayDiscardAsync())
            await LoadAsync(_path);
    }

    private async Task ReloadAsync()
    {
        if (await MayDiscardAsync())
            await LoadAsync(Controller.SelectedFile);
    }

    private async Task<bool> MayDiscardAsync()
    {
        try
        {
            return !Dirty || await JS.InvokeAsync<bool>("confirm", "放弃此页尚未保存的配置？");
        }
        catch (JSException)
        {
            return false;
        }
    }

    private async Task LoadAsync(string path)
    {
        if (_busy)
            return;
        _busy = true;
        try
        {
            var version = Controller.Snapshot.SettingsVersion;
            var document = await Controller.OpenDraftAsync(path, PageClosed);
            AcceptDocument(document, version);
            if (document.Revision is not null)
                await ValidateAsync();
        }
        catch (Exception error) when (!PageClosed.IsCancellationRequested)
        {
            _message = RuntimeSnapshot.DescribeStartError(error, null);
        }
        finally
        {
            _busy = false;
        }
    }

    private void AcceptDocument(SettingsDocument document, long version)
    {
        _document = document;
        _openedVersion = version;
        _path = document.FilePath;
        _fields = SettingsFields.From(document.Settings);
        _baseline = _fields with { };
        _checkedFields = null;
        _message = null;
        _export = document.Revision is null ? null : "data:application/json;base64," + Convert.ToBase64String(ConfigurationStore.ExportSettings(document.Settings));
    }

    private async Task ValidateAsync()
    {
        var fields = _fields with { };
        _checkedTarget = await Controller.CheckDraftAsync(_document! with { Settings = fields.ToSettings() }, PageClosed);
        _checkedFields = fields;
    }

    private Task CheckAsync()
    {
        return ApplyAsync(save: false);
    }

    private Task SaveAsync()
    {
        return ApplyAsync(save: true);
    }

    private async Task ApplyAsync(bool save)
    {
        if (_busy || _document is null || _path != _document.FilePath)
            return;
        _busy = true;
        _checkedFields = null;
        try
        {
            if (save)
            {
                var draft = _document with { Settings = _fields.ToSettings() };
                var saved = await Controller.SaveDraftAsync(draft, _openedVersion, PageClosed);
                AcceptDocument(saved, _openedVersion + 1);
                _message = "已保存配置。";
                try
                {
                    await ValidateAsync();
                }
                catch (ConfigurationException error)
                {
                    _message = $"已保存配置。启动前仍需处理：{RuntimeSnapshot.DescribeStartError(error, null)}";
                }
            }
            else
            {
                await ValidateAsync();
                _message = "草稿校验通过。";
            }
        }
        catch (ConfigurationConflictException)
        {
            _message = "保存冲突。磁盘配置或本管理端选用的版本已改变。草稿已保留，请核对后重载。";
        }
        catch (ConfigurationException error)
        {
            _message = error.Message;
        }
        finally
        {
            _busy = false;
        }
    }
}

using System.Windows;
using System.Windows.Controls;
using AIMaster.Services;

namespace AIMaster;

public partial class GroupChatWindow
{
    private void ResetAgentModelChoices(string? selected)
    {
        _agentModelLookup?.Cancel();
        SetModelChoices(AgentRuntimeModel, BuiltInModelChoices(AgentProvider), selected ?? string.Empty, "使用运行时默认");
        SetAgentModelStatus(null);
    }

    private async void AgentRuntimeModel_DropDownOpened(object sender, EventArgs e)
    {
        var provider = AgentProvider;
        if (_client is not LocalChatRoom || _connection is not { } connection ||
            AgentPanel.Visibility != Visibility.Visible || provider is not ("codex" or "deepseek" or CompatibleRoomConnector.Provider)) return;

        var key = provider == "deepseek" ? GetDeepSeekKey() : null;
        if (provider == "deepseek" && string.IsNullOrWhiteSpace(key))
        {
            SetAgentModelStatus("配置 DeepSeek API Key 后可读取可用模型。");
            return;
        }

        Uri? endpoint = null;
        if (provider == CompatibleRoomConnector.Provider)
        {
            try
            {
                endpoint = CompatibleRoomConnector.ParseEndpoint(AgentEndpointBox.Text);
                key = ReadAgentCredential(endpoint.AbsoluteUri);
            }
            catch (IOException ex) { SetAgentModelStatus(ex.Message); return; }
        }

        _agentModelLookup?.Cancel();
        using var lookup = CancellationTokenSource.CreateLinkedTokenSource(connection.Token);
        _agentModelLookup = lookup;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(lookup.Token);
        deadline.CancelAfter(TimeSpan.FromSeconds(12));
        SetAgentModelStatus("正在读取模型…");
        try
        {
            var options = provider switch
            {
                "codex" => await CodexConnector.ListModelsAsync(deadline.Token),
                CompatibleRoomConnector.Provider => await CompatibleRoomConnector.Shared.ListModelsAsync(endpoint!, key, deadline.Token),
                _ => await DeepSeekRoomConnector.Shared.ListModelsAsync(key!, deadline.Token),
            };
            if (lookup.IsCancellationRequested || !ReferenceEquals(_agentModelLookup, lookup) ||
                (endpoint is not null && !CompatibleRoomConnector.EndpointMatches(endpoint, AgentEndpointBox.Text))) return;
            SetModelChoices(AgentRuntimeModel, options.Concat(BuiltInModelChoices(provider)),
                AgentRuntimeModel.Text, "使用运行时默认");
            SetAgentModelStatus(options.Count == 0 ? "运行时未返回模型，可使用默认或输入模型 ID。" : null);
        }
        catch (Exception ex) when (IsRequestError(ex) || CodexRoomConnector.IsConnectorError(ex))
        {
            if (!lookup.IsCancellationRequested && ReferenceEquals(_agentModelLookup, lookup))
                SetAgentModelStatus("暂时无法读取模型，可使用默认或输入模型 ID。");
        }
        finally
        {
            if (ReferenceEquals(_agentModelLookup, lookup)) _agentModelLookup = null;
        }
    }

    private static IEnumerable<RoomModelOption> BuiltInModelChoices(string provider) =>
        provider == "deepseek" ? [RoomModelOption.Named(DeepSeekRoomConnector.Model)] : [];

    private void SetAgentModelStatus(string? message)
    {
        AgentModelStatus.Text = message ?? string.Empty;
        AgentModelStatus.Visibility = message is null ? Visibility.Collapsed : Visibility.Visible;
    }

    internal static void SetModelChoices(ComboBox box, IEnumerable<RoomModelOption> models, string currentValue, string defaultLabel)
    {
        var items = new List<RoomModelOption> { new(string.Empty, defaultLabel) };
        items.AddRange(models.Where(model => !string.IsNullOrWhiteSpace(model.Id))
            .DistinctBy(model => model.Id, StringComparer.Ordinal));
        var chosen = items.Find(model => model.Id == currentValue);
        if (chosen is null)
        {
            chosen = RoomModelOption.Named(currentValue);
            items.Add(chosen);
        }

        box.ItemsSource = items;
        box.SelectedItem = chosen;
        box.Text = currentValue;
    }
}

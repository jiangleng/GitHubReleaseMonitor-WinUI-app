using GitHubReleaseMonitor.Models;
using GitHubReleaseMonitor.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.UI;

namespace GitHubReleaseMonitor.Dialogs;

/// <summary>
/// AI 模型配置对话框：服务商预设、Base URL、API Key、模型名、目标语言，并可测试连接。
/// 兼容 OpenAI Chat Completions 接口（OpenAI / DeepSeek / 通义千问 / 智谱 / Moonshot / 硅基流动 / Ollama 等）。
/// </summary>
public sealed class AiSettingsDialog : ContentDialog
{
    private sealed record Preset(string Name, string BaseUrl, string Model);

    private static readonly Preset[] Presets =
    {
        new("OpenAI", "https://api.openai.com/v1", "gpt-4o-mini"),
        new("DeepSeek", "https://api.deepseek.com/v1", "deepseek-chat"),
        new("通义千问 (DashScope)", "https://dashscope.aliyuncs.com/compatible-mode/v1", "qwen-plus"),
        new("智谱 GLM", "https://open.bigmodel.cn/api/paas/v4", "glm-4-flash"),
        new("Moonshot Kimi", "https://api.moonshot.cn/v1", "moonshot-v1-8k"),
        new("硅基流动 SiliconFlow", "https://api.siliconflow.cn/v1", "Qwen/Qwen2.5-7B-Instruct"),
        new("本地 Ollama", "http://localhost:11434/v1", "qwen2.5:7b"),
        new("自定义", "", ""),
    };

    private static readonly string[] DefaultLanguages = { "简体中文", "繁體中文", "English", "日本語", "한국어" };
    private static readonly SolidColorBrush HintBrush = new(Color.FromArgb(255, 96, 94, 92));
    private static readonly SolidColorBrush ErrorBrush = new(Color.FromArgb(255, 0xD1, 0x34, 0x38));
    private static readonly SolidColorBrush SuccessBrush = new(Color.FromArgb(255, 0x10, 0x7C, 0x10));

    private readonly AppSettings _source;
    private readonly AiTranslationService _translator = new();

    private readonly ToggleSwitch _enabledSwitch;
    private readonly ComboBox _presetBox;
    private readonly TextBox _baseUrlBox;
    private readonly PasswordBox _apiKeyBox;
    private readonly TextBox _modelBox;
    private readonly Button _fetchModelsButton;
    private readonly ComboBox _modelsBox;
    private readonly TextBlock _modelsInfo;
    private readonly ComboBox _languageBox;
    private readonly NumberBox _concurrencyBox;
    private readonly TextBox _customPromptBox;
    private readonly TextBox _glossaryBox;
    private readonly Button _clearCacheButton;
    private readonly TextBlock _clearCacheInfo;
    private readonly Func<Task<int>>? _clearCache;
    private readonly TextBlock _presetHint;
    private readonly TextBlock _testResult;
    private readonly TextBlock _errorText;
    private readonly Button _testButton;

    private CancellationTokenSource? _testCts;
    private CancellationTokenSource? _fetchCts;
    private bool _settingModel;
    private bool _closed;

    public AppSettings? Result { get; private set; }

    public AiSettingsDialog(AppSettings current, Func<Task<int>>? clearCache = null)
    {
        _source = current;
        _clearCache = clearCache;
        Title = "AI 模型配置";
        PrimaryButtonText = "保存";
        CloseButtonText = "取消";
        DefaultButton = ContentDialogButton.Primary;
        MinWidth = 520;

        _enabledSwitch = new ToggleSwitch
        {
            Header = "启用 AI 翻译",
            OnContent = "开",
            OffContent = "关",
            IsOn = current.AiEnabled,
        };

        _presetBox = new ComboBox
        {
            HorizontalAlignment = HorizontalAlignment.Stretch,
            ItemsSource = Presets.Select(p => p.Name).ToList(),
            SelectedIndex = ResolvePresetIndex(current),
        };

        _baseUrlBox = new TextBox
        {
            Text = string.IsNullOrWhiteSpace(current.AiBaseUrl) ? "https://api.openai.com/v1" : current.AiBaseUrl,
            PlaceholderText = "https://api.openai.com/v1",
            AcceptsReturn = false,
        };

        _apiKeyBox = new PasswordBox
        {
            Password = current.AiApiKey ?? "",
            PlaceholderText = "sk-...（本地 Ollama 可留空）",
        };

        _modelBox = new TextBox
        {
            Text = current.AiModel ?? "",
            PlaceholderText = "输入模型名，或点击「获取模型列表」后选择",
            AcceptsReturn = false,
        };

        _fetchModelsButton = new Button { Content = "获取模型列表" };
        _fetchModelsButton.Click += OnFetchModelsClick;

        var modelRow = new Grid { ColumnSpacing = 8 };
        modelRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        modelRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        Grid.SetColumn(_modelBox, 0);
        Grid.SetColumn(_fetchModelsButton, 1);
        modelRow.Children.Add(_modelBox);
        modelRow.Children.Add(_fetchModelsButton);

        _modelsBox = new ComboBox
        {
            HorizontalAlignment = HorizontalAlignment.Stretch,
            PlaceholderText = "从检测到的模型中选择",
            Visibility = Visibility.Collapsed,
        };
        _modelsBox.SelectionChanged += OnDetectedModelChanged;

        _modelsInfo = new TextBlock
        {
            FontSize = 11,
            Foreground = HintBrush,
            TextWrapping = TextWrapping.Wrap,
            Visibility = Visibility.Collapsed,
        };

        var modelsPanel = new StackPanel { Spacing = 4 };
        modelsPanel.Children.Add(_modelsBox);
        modelsPanel.Children.Add(_modelsInfo);

        var languages = DefaultLanguages.ToList();
        var target = string.IsNullOrWhiteSpace(current.AiTargetLanguage) ? "简体中文" : current.AiTargetLanguage.Trim();
        if (!languages.Contains(target, StringComparer.OrdinalIgnoreCase)) languages.Add(target);
        _languageBox = new ComboBox
        {
            HorizontalAlignment = HorizontalAlignment.Stretch,
            IsEditable = true,
            ItemsSource = languages,
            SelectedItem = languages.First(l => string.Equals(l, target, StringComparison.OrdinalIgnoreCase)),
            Text = target,
        };

        _concurrencyBox = new NumberBox
        {
            Minimum = 1,
            Maximum = 6,
            SmallChange = 1,
            LargeChange = 2,
            Value = current.AiMaxConcurrency <= 0 ? 3 : Math.Clamp(current.AiMaxConcurrency, 1, 6),
            SpinButtonPlacementMode = NumberBoxSpinButtonPlacementMode.Compact,
        };

        _customPromptBox = new TextBox
        {
            Text = current.AiCustomPrompt ?? "",
            PlaceholderText = "可选：附加翻译要求，例如保留产品名不译、语气简洁等",
            AcceptsReturn = true,
            TextWrapping = TextWrapping.Wrap,
            MinHeight = 64,
            MaxLength = 2000,
        };

        _glossaryBox = new TextBox
        {
            Text = current.AiGlossary ?? "",
            PlaceholderText = "可选：每行一条“原文=译文”，例如 API=接口、Release=发布版；翻译时会严格要求模型采用",
            AcceptsReturn = true,
            TextWrapping = TextWrapping.Wrap,
            MinHeight = 64,
            MaxLength = 3000,
        };

        _clearCacheButton = new Button
        {
            Content = "清空翻译缓存",
            IsEnabled = clearCache is not null,
        };
        _clearCacheButton.Click += OnClearCacheClick;

        _clearCacheInfo = new TextBlock
        {
            FontSize = 11,
            Foreground = HintBrush,
            TextWrapping = TextWrapping.Wrap,
            Text = "译文按「项目 + Release 版本 + 目标语言」缓存到本机 translation-cache.json；清空后下次翻译会重新请求模型。",
        };

        _presetHint = new TextBlock
        {
            FontSize = 11,
            Foreground = HintBrush,
            TextWrapping = TextWrapping.Wrap,
            Text = "接口需兼容 OpenAI Chat Completions（POST {Base URL}/chat/completions）。选择预设会自动填入 Base URL 与示例模型，仍可手动修改；可点击「获取模型列表」从 {Base URL}/models 检测接口支持的模型。",
        };

        _testButton = new Button { Content = "测试连接", HorizontalAlignment = HorizontalAlignment.Left };
        _testButton.Click += OnTestClick;

        _testResult = new TextBlock
        {
            FontSize = 12,
            TextWrapping = TextWrapping.Wrap,
            Visibility = Visibility.Collapsed,
        };

        _errorText = new TextBlock
        {
            FontSize = 12,
            Foreground = ErrorBrush,
            TextWrapping = TextWrapping.Wrap,
            Visibility = Visibility.Collapsed,
        };

        var testRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10 };
        testRow.Children.Add(_testButton);
        testRow.Children.Add(_testResult);

        var panel = new StackPanel { Spacing = 10, MinWidth = 470 };
        panel.Children.Add(_enabledSwitch);
        panel.Children.Add(Labeled("服务商预设", _presetBox));
        panel.Children.Add(Labeled("API Base URL", _baseUrlBox));
        panel.Children.Add(Labeled("API Key", _apiKeyBox));
        panel.Children.Add(Labeled("模型名称", modelRow));
        panel.Children.Add(modelsPanel);
        panel.Children.Add(Labeled("翻译目标语言（可从列表选择，也可直接输入如“繁體中文”“Français”）", _languageBox));
        panel.Children.Add(Labeled("并行翻译并发数（1–6，默认 3；越高越快但可能触发接口限流）", _concurrencyBox));
        panel.Children.Add(Labeled("附加翻译要求（可选）", _customPromptBox));
        panel.Children.Add(Labeled("术语表（可选，每行“原文=译文”；修改后旧译文缓存会自动失效）", _glossaryBox));
        panel.Children.Add(new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 10,
            Children = { _clearCacheButton },
        });
        panel.Children.Add(_clearCacheInfo);
        panel.Children.Add(_presetHint);
        panel.Children.Add(new TextBlock
        {
            Text = "API Key 会以明文保存在本机 %LocalAppData%\\GitHubReleaseMonitor\\settings.json，请勿在公共电脑上保存密钥。只有在点击「AI 翻译」或「测试连接」时才会把更新说明发送到上述接口。",
            FontSize = 11,
            Foreground = HintBrush,
            TextWrapping = TextWrapping.Wrap,
        });
        panel.Children.Add(testRow);
        panel.Children.Add(_errorText);

        Content = new ScrollViewer
        {
            Content = panel,
            MaxHeight = 620,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
        };

        _presetBox.SelectionChanged += OnPresetChanged;
        PrimaryButtonClick += OnPrimaryButtonClick;
        Closed += (_, _) =>
        {
            _closed = true;
            try
            {
                _testCts?.Cancel();
                _fetchCts?.Cancel();
            }
            catch
            {
                // 忽略关闭时的取消异常
            }
        };
    }

    private static int ResolvePresetIndex(AppSettings current)
    {
        var url = NormalizeUrl(current.AiBaseUrl);
        var model = (current.AiModel ?? "").Trim();
        for (var i = 0; i < Presets.Length - 1; i++)
        {
            if (string.Equals(NormalizeUrl(Presets[i].BaseUrl), url, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(Presets[i].Model, model, StringComparison.OrdinalIgnoreCase))
                return i;
        }
        return Presets.Length - 1; // 自定义
    }

    private static string NormalizeUrl(string? url) => (url ?? "").Trim().TrimEnd('/');

    private void OnPresetChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_closed) return;
        var index = _presetBox.SelectedIndex;
        if (index < 0 || index >= Presets.Length) return;

        var preset = Presets[index];
        if (preset.BaseUrl.Length == 0) return; // 自定义：保留用户输入

        _baseUrlBox.Text = preset.BaseUrl;
        _modelBox.Text = preset.Model;
        _errorText.Visibility = Visibility.Collapsed;
        ResetDetectedModels();
    }

    private void ResetDetectedModels(string? info = null, bool isError = false)
    {
        _settingModel = true;
        try
        {
            _modelsBox.ItemsSource = null;
            _modelsBox.SelectedIndex = -1;
            _modelsBox.Visibility = Visibility.Collapsed;
        }
        finally
        {
            _settingModel = false;
        }

        if (string.IsNullOrEmpty(info))
        {
            _modelsInfo.Visibility = Visibility.Collapsed;
            return;
        }

        _modelsInfo.Text = info;
        _modelsInfo.Foreground = isError ? ErrorBrush : HintBrush;
        _modelsInfo.Visibility = Visibility.Visible;
    }

    private void OnDetectedModelChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_settingModel || _closed) return;
        if (_modelsBox.SelectedItem is string model && model.Length > 0)
        {
            _modelBox.Text = model;
            ShowTestResult($"已选择模型：{model}，点击「测试连接」确认该模型当前可用。", isError: false);
        }
    }

    private async void OnFetchModelsClick(object sender, RoutedEventArgs e) => await FetchModelsAsync();

    private async Task FetchModelsAsync()
    {
        var settings = BuildSettings(forceEnabled: true);
        if (!AiTranslationService.IsValidEndpoint(settings.AiBaseUrl))
        {
            ResetDetectedModels("API Base URL 无效，请填写 http/https 开头的完整地址。", isError: true);
            return;
        }

        _fetchModelsButton.IsEnabled = false;
        _testButton.IsEnabled = false;
        ResetDetectedModels("正在检测可用模型（GET /models）...");

        try
        {
            _fetchCts?.Dispose();
            _fetchCts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            var models = await _translator.FetchModelsAsync(settings, _fetchCts.Token);
            if (_closed) return;

            _settingModel = true;
            try
            {
                _modelsBox.ItemsSource = models;
                var current = _modelBox.Text.Trim();
                var index = -1;
                for (var i = 0; i < models.Count; i++)
                {
                    if (string.Equals(models[i], current, StringComparison.OrdinalIgnoreCase))
                    {
                        index = i;
                        break;
                    }
                }
                _modelsBox.SelectedIndex = index;
            }
            finally
            {
                _settingModel = false;
            }

            _modelsBox.Visibility = Visibility.Visible;
            _modelsInfo.Text = $"检测到 {models.Count} 个模型，请在下方列表中选择（选中后自动填入模型名称）；若当前模型不在列表中，可手动填写。";
            _modelsInfo.Foreground = SuccessBrush;
            _modelsInfo.Visibility = Visibility.Visible;
        }
        catch (Exception ex)
        {
            if (_closed) return;
            ResetDetectedModels($"获取模型列表失败：{ex.Message}", isError: true);
        }
        finally
        {
            if (!_closed)
            {
                _fetchModelsButton.IsEnabled = true;
                _testButton.IsEnabled = true;
            }
        }
    }

    private AppSettings BuildSettings(bool forceEnabled = false)
    {
        var result = _source.Clone();
        result.AiEnabled = forceEnabled || _enabledSwitch.IsOn;
        result.AiBaseUrl = _baseUrlBox.Text.Trim();
        result.AiApiKey = _apiKeyBox.Password.Trim();
        result.AiModel = _modelBox.Text.Trim();
        result.AiTargetLanguage = ResolveSelectedLanguage(_languageBox);
        var concurrency = double.IsNaN(_concurrencyBox.Value) ? 3 : (int)Math.Round(_concurrencyBox.Value);
        result.AiMaxConcurrency = Math.Clamp(concurrency, 1, 6);
        result.AiCustomPrompt = (_customPromptBox.Text ?? "").Trim();
        result.AiGlossary = (_glossaryBox.Text ?? "").Trim();
        return result;
    }

    private static string ResolveSelectedLanguage(ComboBox languageBox)
    {
        var typed = (languageBox.Text ?? "").Trim();
        if (typed.Length > 0) return typed;
        return languageBox.SelectedItem is string selected && selected.Trim().Length > 0 ? selected.Trim() : "简体中文";
    }

    private void OnPrimaryButtonClick(ContentDialog sender, ContentDialogButtonClickEventArgs args)
    {
        var baseUrl = _baseUrlBox.Text.Trim();
        var model = _modelBox.Text.Trim();

        if (_enabledSwitch.IsOn)
        {
            if (!AiTranslationService.IsValidEndpoint(baseUrl))
            {
                args.Cancel = true;
                ShowError("API Base URL 无效：需为 http:// 或 https:// 开头的完整地址，例如 https://api.deepseek.com/v1。");
                return;
            }

            if (model.Length == 0)
            {
                args.Cancel = true;
                ShowError("请填写模型名称，例如 deepseek-chat、gpt-4o-mini、qwen-plus。");
                return;
            }
        }

        _errorText.Visibility = Visibility.Collapsed;
        Result = BuildSettings();
    }

    private async void OnClearCacheClick(object sender, RoutedEventArgs e)
    {
        if (_clearCache is null) return;
        _clearCacheButton.IsEnabled = false;
        _clearCacheInfo.Text = "正在清空翻译缓存...";
        try
        {
            var removed = await _clearCache();
            if (_closed) return;
            _clearCacheInfo.Text = $"已清空翻译缓存：移除 {removed} 条记录。";
        }
        catch (Exception ex)
        {
            if (_closed) return;
            _clearCacheInfo.Text = $"清空翻译缓存失败：{ex.Message}";
        }
        finally
        {
            if (!_closed) _clearCacheButton.IsEnabled = true;
        }
    }

    private async void OnTestClick(object sender, RoutedEventArgs e)
    {
        var settings = BuildSettings(forceEnabled: true);
        if (!AiTranslationService.IsValidEndpoint(settings.AiBaseUrl))
        {
            ShowTestResult("API Base URL 无效，请填写 http/https 开头的完整地址。", isError: true);
            return;
        }

        if (string.IsNullOrWhiteSpace(settings.AiModel))
        {
            ShowTestResult("请先填写模型名称。", isError: true);
            return;
        }

        _testButton.IsEnabled = false;
        ShowTestResult("正在测试连接...", isError: false);

        try
        {
            _testCts?.Dispose();
            _testCts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            var reply = await _translator.TestAsync(settings, _testCts.Token);
            if (_closed) return;
            if (reply.Length > 80) reply = reply[..80] + "…";
            ShowTestResult($"连接成功，模型回复：{reply}", isError: false, success: true);
        }
        catch (Exception ex)
        {
            if (_closed) return;
            ShowTestResult($"连接失败：{ex.Message}", isError: true);
        }
        finally
        {
            if (!_closed) _testButton.IsEnabled = true;
        }
    }

    private void ShowTestResult(string text, bool isError, bool success = false)
    {
        _testResult.Text = text;
        _testResult.Foreground = isError ? ErrorBrush : success ? SuccessBrush : HintBrush;
        _testResult.Visibility = Visibility.Visible;
    }

    private void ShowError(string message)
    {
        _errorText.Text = message;
        _errorText.Visibility = Visibility.Visible;
    }

    private static StackPanel Labeled(string label, FrameworkElement child)
    {
        var panel = new StackPanel { Spacing = 4 };
        panel.Children.Add(new TextBlock { Text = label, FontSize = 12, Foreground = HintBrush });
        panel.Children.Add(child);
        return panel;
    }
}

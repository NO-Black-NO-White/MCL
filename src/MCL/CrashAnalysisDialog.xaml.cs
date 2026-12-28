using System.Windows;
using MCL.Services;

namespace MCL;

public partial class CrashAnalysisDialog : Window
{
    internal CrashAnalysisDialog(string versionName, GameCrashAnalysis analysis)
    {
        InitializeComponent();
        GameLabel.Text = $"{versionName} · 退出码 {analysis.ExitCode}";
        Overview.Text = analysis.Findings.Count == 0
            ? $"{analysis.Summary}\n可在「运行日志」中查看完整输出。"
            : "先处理加载器明确指出的依赖问题，再验证可能的冲突。";
        Findings.ItemsSource = analysis.Findings;
        SourcesLabel.Text = $"已检查本次运行的来源：{string.Join("、", analysis.Sources)}";
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        MainWindow.ApplyWindowCaption(this);
    }
}

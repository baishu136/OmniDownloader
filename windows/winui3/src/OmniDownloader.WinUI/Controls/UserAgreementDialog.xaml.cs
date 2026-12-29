using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Documents;
using OmniDownloader.WinUI.Core.Services;

namespace OmniDownloader.WinUI.Controls;

public sealed partial class UserAgreementDialog : ContentDialog
{
    private readonly bool _requireConsent;
    private readonly Func<string, string> _t;
    private readonly UserAgreementDocument _document;
    private bool _decisionMade;
    private bool _rendered;

    public bool Accepted { get; private set; }

    public UserAgreementDialog(UserAgreementDocument document, bool requireConsent, bool isUpdate, Func<string, string> t)
    {
        InitializeComponent();
        _document = document;
        _requireConsent = requireConsent;
        _t = t;

        DocTitleText.Text = document.Title;

        if (requireConsent)
        {
            ConsentTitleText.Text = isUpdate ? t("用户协议已更新") : t("用户协议");
            ConsentNoteText.Text = isUpdate
                ? t("协议条款已更新，请重新确认后继续使用。")
                : t("使用前请阅读并同意以下协议。");
            ViewTermsLinkText.Text = t("用户协议与免责声明");
            StartUseBtn.Content = t("开始使用");
            ExitBtn.Content = t("退出");
            DocCloseBtn.Content = t("返回");

            ConsentView.Visibility = Visibility.Visible;
            DocumentView.Visibility = Visibility.Collapsed;
            UpdateAgreeVisual();
        }
        else
        {
            _decisionMade = true;
            DocCloseBtn.Content = t("关闭");
            ConsentView.Visibility = Visibility.Collapsed;
            DocumentView.Visibility = Visibility.Visible;
            EnsureDocumentRendered();
        }
    }

    private void Dialog_Closing(ContentDialog sender, ContentDialogClosingEventArgs args)
    {
        if (!_requireConsent) return;
        // 阅读全文视图按 Esc 时退回同意视图，其余非按钮关闭一律拦截。
        if (DocumentView.Visibility == Visibility.Visible)
        {
            args.Cancel = true;
            ShowConsentView();
            return;
        }
        if (!_decisionMade && args.Result == ContentDialogResult.None)
        {
            args.Cancel = true;
        }
    }

    private void ViewTermsLinkBtn_Click(object sender, RoutedEventArgs e)
    {
        EnsureDocumentRendered();
        ConsentView.Visibility = Visibility.Collapsed;
        DocumentView.Visibility = Visibility.Visible;
    }

    private void ShowConsentView()
    {
        DocumentView.Visibility = Visibility.Collapsed;
        ConsentView.Visibility = Visibility.Visible;
    }

    private void AgreeCircleToggle_Changed(object sender, RoutedEventArgs e) => UpdateAgreeVisual();

    private void UpdateAgreeVisual()
    {
        var isChecked = AgreeCircleToggle.IsChecked == true;
        AgreeCircleBorder.Visibility = isChecked ? Visibility.Collapsed : Visibility.Visible;
        AgreeCircleFill.Visibility = isChecked ? Visibility.Visible : Visibility.Collapsed;
        AgreeCircleCheck.Visibility = isChecked ? Visibility.Visible : Visibility.Collapsed;
        StartUseBtn.IsEnabled = isChecked;
    }

    private void StartUseBtn_Click(object sender, RoutedEventArgs e)
    {
        if (AgreeCircleToggle.IsChecked != true) return;
        Accepted = true;
        _decisionMade = true;
        Hide();
    }

    private void ExitBtn_Click(object sender, RoutedEventArgs e)
    {
        Accepted = false;
        _decisionMade = true;
        Hide();
    }

    private void DocCloseBtn_Click(object sender, RoutedEventArgs e)
    {
        if (_requireConsent)
        {
            ShowConsentView();
        }
        else
        {
            Hide();
        }
    }

    private void EnsureDocumentRendered()
    {
        if (_rendered) return;
        _rendered = true;
        ContentHost.Children.Clear();

        var blocks = UserAgreementService.ParseMarkdownBlocks(_document.Markdown);
        foreach (var block in blocks)
        {
            // 不从 Application.Current.Resources 抓画刷，保持继承 ContentDialog 的 ActualTheme 高对比前景色。
            var rtb = new RichTextBlock
            {
                TextWrapping = TextWrapping.Wrap,
                IsTextSelectionEnabled = true,
                LineHeight = 20
            };

            var paragraph = new Paragraph();
            switch (block.Kind)
            {
                case UserAgreementBlockKind.Title:
                    rtb.FontSize = 15.5;
                    rtb.FontWeight = FontWeights.SemiBold;
                    rtb.Margin = new Thickness(0, 0, 0, 2);
                    break;
                case UserAgreementBlockKind.Heading:
                    rtb.FontSize = 14;
                    rtb.FontWeight = FontWeights.SemiBold;
                    rtb.Margin = new Thickness(0, 6, 0, 0);
                    break;
                case UserAgreementBlockKind.Bullet:
                    rtb.FontSize = 13;
                    rtb.Margin = new Thickness(14, 0, 0, 0);
                    paragraph.Inlines.Add(new Run { Text = "• " });
                    break;
                default:
                    rtb.FontSize = 13;
                    break;
            }

            foreach (var runSpec in block.Runs)
            {
                paragraph.Inlines.Add(new Run
                {
                    Text = runSpec.Text,
                    FontWeight = runSpec.IsBold ? FontWeights.SemiBold : FontWeights.Normal
                });
            }

            rtb.Blocks.Add(paragraph);
            ContentHost.Children.Add(rtb);
        }
    }
}

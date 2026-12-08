using System;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Navigation;
using System.Windows.Media;

namespace AIMaster
{
    /// <summary>
    /// Renders chat message bodies with a readable typographic hierarchy: bare URLs become links,
    /// @mentions are emphasized, inline and fenced code use a monospace face. Attached to a
    /// <see cref="RichTextBox"/> through <see cref="SourceProperty"/> so message templates stay declarative.
    /// </summary>
    public static class MessageTextFormat
    {
        internal const string QuoteMarker = "> 引用 ";
        private static readonly Regex TokenPattern = new(
            @"https?://[^\s<>""'`]+|(?<![\p{L}\p{N}_])@[\p{L}\p{N}_\-·]+|`[^`\n]+`|\*\*(?<strong>(?!\s)[^*]+?(?<!\s))\*\*",
            RegexOptions.Compiled | RegexOptions.CultureInvariant);

        private static readonly char[] UrlTrailingPunctuation =
        {
            '.', ',', ';', ':', '!', '?', ')', ']', '}', '>', '。', '，', '、', '；', '：', '！', '？', '）', '】', '》', '…'
        };

        private static readonly FontFamily CodeFont = new("Cascadia Mono, Consolas, Courier New, Microsoft YaHei UI");

        public static readonly DependencyProperty SourceProperty = DependencyProperty.RegisterAttached(
            "Source", typeof(string), typeof(MessageTextFormat),
            new PropertyMetadata(null, OnSourceChanged));

        public static string? GetSource(DependencyObject element) => (string?)element.GetValue(SourceProperty);

        public static void SetSource(DependencyObject element, string? value) => element.SetValue(SourceProperty, value);

        internal static string WithoutQuote(string text)
        {
            if (!text.StartsWith(QuoteMarker, StringComparison.Ordinal)) return text;
            var separator = text.IndexOf("\n\n", StringComparison.Ordinal);
            if (separator >= 0) return text[(separator + 2)..];
            separator = text.IndexOf("\r\n\r\n", StringComparison.Ordinal);
            return separator >= 0 ? text[(separator + 4)..] : text;
        }

        private static void OnSourceChanged(DependencyObject element, DependencyPropertyChangedEventArgs args)
        {
            if (element is not RichTextBox box) return;

            var paragraph = new Paragraph
            {
                Margin = new Thickness(0),
                LineHeight = 23,
                LineStackingStrategy = LineStackingStrategy.BlockLineHeight,
            };
            if (args.NewValue is string { Length: > 0 } text) Append(paragraph.Inlines, text);
            box.Document = new FlowDocument(paragraph) { PagePadding = new Thickness(0) };
            box.MaxWidth = MeasureContentWidth(box, paragraph);
        }

        private static double MeasureContentWidth(RichTextBox box, Paragraph paragraph)
        {
            var longest = 0d;
            var line = 0d;
            var pixelsPerDip = VisualTreeHelper.GetDpi(box).PixelsPerDip;
            void Measure(InlineCollection inlines)
            {
                foreach (var inline in inlines)
                {
                    if (inline is LineBreak)
                    {
                        longest = Math.Max(longest, line);
                        line = 0;
                    }
                    else if (inline is Span span) Measure(span.Inlines);
                    else if (inline is Run { Text.Length: > 0 } run)
                    {
                        var typeface = new Typeface(run.FontFamily, run.FontStyle, run.FontWeight, run.FontStretch);
                        var text = new FormattedText(run.Text, CultureInfo.CurrentUICulture, box.FlowDirection,
                            typeface, run.FontSize, Brushes.Transparent, pixelsPerDip);
                        line += text.WidthIncludingTrailingWhitespace;
                    }
                }
            }
            Measure(paragraph.Inlines);
            // FlowDocument lays out styled spans together and may choose a wider font fallback.
            return Math.Ceiling(Math.Max(longest, line) * 1.035) + 8;
        }

        private static void Append(InlineCollection inlines, string text)
        {
            var inFence = false;
            var hasLine = false;
            var inQuote = text.StartsWith(QuoteMarker, StringComparison.Ordinal);
            foreach (var line in text.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n'))
            {
                if (inQuote && line.StartsWith("> ", StringComparison.Ordinal))
                {
                    if (hasLine) inlines.Add(new LineBreak());
                    var quote = new Run(line[2..]) { FontWeight = hasLine ? FontWeights.Normal : FontWeights.SemiBold };
                    quote.SetResourceReference(TextElement.ForegroundProperty, hasLine ? "Muted" : "ChatLink");
                    inlines.Add(quote);
                    hasLine = true;
                    continue;
                }
                inQuote = false;
                var trimmed = line.Trim();
                if ((!inFence && trimmed.StartsWith("```", StringComparison.Ordinal)) || (inFence && trimmed == "```"))
                {
                    inFence = !inFence;
                    continue;
                }

                if (hasLine) inlines.Add(new LineBreak());
                hasLine = true;
                if (inFence)
                    inlines.Add(CreateCode(line));
                else
                    AppendProseLine(inlines, line);
            }
        }

        private static void AppendProseLine(InlineCollection inlines, string line)
        {
            var cursor = 0;
            foreach (Match match in TokenPattern.Matches(line))
            {
                if (match.Index > cursor) inlines.Add(new Run(line[cursor..match.Index]));
                var token = match.Value;
                if (match.Groups["strong"] is { Success: true } strong)
                {
                    var span = new Bold();
                    AppendProseLine(span.Inlines, strong.Value);
                    inlines.Add(span);
                }
                else if (token.StartsWith("http", StringComparison.Ordinal))
                {
                    var url = TrimUrl(token);
                    if (Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https")
                    {
                        inlines.Add(CreateLink(url, uri));
                        if (url.Length < token.Length) inlines.Add(new Run(token[url.Length..]));
                    }
                    else inlines.Add(new Run(token));
                }
                else if (token[0] == '@')
                {
                    var mention = new Run(token) { FontWeight = FontWeights.SemiBold };
                    mention.SetResourceReference(TextElement.ForegroundProperty, "ChatMention");
                    inlines.Add(mention);
                }
                else
                {
                    var body = token.Length > 2 ? token[1..^1] : token;
                    inlines.Add(CreateCode(body));
                }
                cursor = match.Index + match.Length;
            }
            if (cursor < line.Length) inlines.Add(new Run(line[cursor..]));
        }

        private static string TrimUrl(string token)
        {
            var end = token.Length;
            while (end > 0 && Array.IndexOf(UrlTrailingPunctuation, token[end - 1]) >= 0)
            {
                var closing = token[end - 1];
                var opening = closing switch { ')' => '(', ']' => '[', '}' => '{', _ => '\0' };
                if (opening != '\0')
                {
                    var balance = 0;
                    foreach (var character in token.AsSpan(0, end))
                    {
                        if (character == opening) balance++;
                        else if (character == closing) balance--;
                    }
                    if (balance >= 0) break;
                }
                end--;
            }
            return token[..end];
        }

        private static Hyperlink CreateLink(string url, Uri uri)
        {
            var link = new Hyperlink(new Run(url))
            {
                TextDecorations = System.Windows.TextDecorations.Underline,
                FontWeight = FontWeights.SemiBold,
                Cursor = Cursors.Hand,
                ToolTip = url,
                NavigateUri = uri
            };
            link.SetResourceReference(TextElement.ForegroundProperty, "ChatLink");
            link.RequestNavigate += OnLinkNavigate;
            return link;
        }

        private static void OnLinkNavigate(object sender, RequestNavigateEventArgs args)
        {
            args.Handled = true;
            OpenUrl(args.Uri);
        }

        private static void OpenUrl(Uri uri)
        {
            if (uri.Scheme is not ("http" or "https")) return;
            try
            {
                Process.Start(new ProcessStartInfo(uri.AbsoluteUri) { UseShellExecute = true });
            }
            catch (Exception error) when (error is Win32Exception or InvalidOperationException or NotSupportedException)
            {
                // A missing default browser must not break the conversation rendering.
            }
        }

        private static Run CreateCode(string text)
        {
            var run = new Run(text) { FontFamily = CodeFont };
            run.SetResourceReference(TextElement.BackgroundProperty, "ChatCodeSurface");
            run.SetResourceReference(TextElement.ForegroundProperty, "ChatCodeInk");
            return run;
        }
    }
}

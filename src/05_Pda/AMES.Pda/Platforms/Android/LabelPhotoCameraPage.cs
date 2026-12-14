using Android.Gms.Extensions;
using AndroidX.Camera.Core;
using AndroidX.Camera.View;
using Bitmap = Android.Graphics.Bitmap;
using ViewGroup = Android.Views.ViewGroup;
using AMES.Contracts.Dto;
using AMES.Pda.Services;
using BarcodeScanning;
using Xamarin.Google.MLKit.Vision.Common;
using Xamarin.Google.MLKit.Vision.Text;
using Xamarin.Google.MLKit.Vision.Text.Latin;
using Microsoft.Maui.Graphics;

namespace AMES.Pda;

internal sealed class LabelPhotoCameraPage : ContentPage
{
    private const float AimWidth = .64f;
    private static readonly Color RecognizedTextColor = Color.FromArgb("#CCFFAA");
    private readonly TaskCompletionSource<string?> _result = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly CameraView _camera = new()
    {
        TapToFocusEnabled = true,
        PauseScanning = true,
        VibrationOnDetected = false,
    };
    private readonly Label _hint = new()
    {
        Text = "Center the crosshair on a part number or name, then tap its block.",
        TextColor = Colors.White,
        HorizontalTextAlignment = TextAlignment.Center,
    };
    private readonly FocusGuide _guide = new();
    private readonly PdaPartText _partText;
    private readonly GraphicsView _overlay;
    private readonly AbsoluteLayout _focusedCaptionLayer = new() { IsVisible = false, InputTransparent = true };
    private readonly Border _focusedCaptionBlock;
    private readonly Label _focusedCaption = new()
    {
        FontSize = 13,
        MaxLines = 2,
        LineBreakMode = LineBreakMode.TailTruncation,
        VerticalTextAlignment = TextAlignment.Center,
    };
    private readonly AbsoluteLayout _partResults = new() { IsVisible = false };
    private readonly Border _partBlock;
    private readonly Label _partBlockTitle = new() { TextColor = RecognizedTextColor, FontAttributes = FontAttributes.Bold, LineBreakMode = LineBreakMode.TailTruncation };
    private readonly CollectionView _partChoices = new() { SelectionMode = SelectionMode.Single };
    private PreviewView? _nativePreview;
    private bool _closed;

    private LabelPhotoCameraPage(IReadOnlyList<LocalLabelPart> parts)
    {
        _partText = new PdaPartText(parts);
        BackgroundColor = Color.FromArgb("#111827");
        var preview = new Grid { HeightRequest = 252, IsClippedToBounds = true, BackgroundColor = Colors.Black };
        preview.Add(_camera);
        _overlay = new GraphicsView { Drawable = _guide };
        var tap = new TapGestureRecognizer();
        tap.Tapped += async (_, e) =>
        {
            if (_closed || e.GetPosition(_overlay) is not { } point) return;
            if (_guide.LineAt(point, (float)_overlay.Width, (float)_overlay.Height) is { } line)
            {
                if (line.Matches.Count == 1) await FinishAsync(line.Matches[0].PartNo);
                else ShowPartChoices(line);
            }
            else
                FocusAt(point);
        };
        _overlay.GestureRecognizers.Add(tap);
        preview.Add(_overlay);
        _focusedCaptionBlock = new Border
        {
            Stroke = Colors.LimeGreen,
            StrokeShape = new Microsoft.Maui.Controls.Shapes.RoundRectangle { CornerRadius = 3 },
            BackgroundColor = Color.FromArgb("#D0155438"),
            Padding = new Thickness(7, 0),
            Content = _focusedCaption,
        };
        _focusedCaptionLayer.Add(_focusedCaptionBlock);
        preview.Add(_focusedCaptionLayer);
        _partBlock = CreatePartBlock();
        _partResults.Add(_partBlock);
        preview.Add(_partResults);
        var cancel = new Button { Text = "Cancel", BackgroundColor = Color.FromArgb("#334155"), TextColor = Colors.White };
        cancel.Clicked += async (_, _) => await FinishAsync(null);
        Content = new VerticalStackLayout
        {
            MaximumWidthRequest = 480,
            VerticalOptions = LayoutOptions.Center,
            Padding = new Thickness(16),
            Spacing = 12,
            Children = { preview, _hint, cancel },
        };
    }

    public static Task<string?> OpenAsync(IReadOnlyList<LocalLabelPart> parts) => MainThread.InvokeOnMainThreadAsync(async () =>
    {
        if (await Permissions.RequestAsync<Permissions.Camera>() != PermissionStatus.Granted)
            throw new InvalidOperationException("Allow camera access to recognize text.");
        var host = Application.Current?.Windows.FirstOrDefault()?.Page
            ?? throw new InvalidOperationException("Camera is unavailable.");
        var page = new LabelPhotoCameraPage(parts);
        await host.Navigation.PushModalAsync(page);
        return await page._result.Task;
    });

    protected override void OnAppearing()
    {
        base.OnAppearing();
        _camera.CameraEnabled = true;
        _ = DetectTextAsync();
    }

    protected override void OnDisappearing()
    {
        _camera.CameraEnabled = false;
        if (!_closed) _result.TrySetResult(null);
        base.OnDisappearing();
    }

    protected override bool OnBackButtonPressed()
    {
        if (_partResults.IsVisible) ClosePartChoices();
        else _ = FinishAsync(null);
        return true;
    }

    private async Task DetectTextAsync()
    {
        try
        {
            using var recognizer = TextRecognition.GetClient(TextRecognizerOptions.DefaultOptions);
            try
            {
                string? lastText = null;
                var matchedText = "";
                IReadOnlyList<LocalLabelPart> matches = [];
                while (!_closed && !_result.Task.IsCompleted)
                {
                    if (_partResults.IsVisible)
                    {
                        await Task.Delay(240);
                        continue;
                    }
                    using var frame = GetPreviewFrame();
                    if (frame is not null)
                    {
                        using var input = InputImage.FromBitmap(frame, 0);
                        using var operation = recognizer.Process(input);
                        using var found = await operation.AsAsync<Text>();
                        if (_closed || _result.Task.IsCompleted) return;
                        if (_partResults.IsVisible) continue;

                        RecognizedLine? line = null;
                        if (FindAimedLine(found, frame.Width, frame.Height) is { } aimed)
                        {
                            if (aimed.Text != lastText)
                            {
                                lastText = aimed.Text;
                                matches = _partText.Find(aimed.Text, out matchedText);
                            }
                            if (matches.Count > 0) line = new RecognizedLine(aimed.Text, matchedText, matches, aimed.Bounds);
                        }
                        ShowFocusedLine(line);
                    }
                    await Task.Delay(240);
                }
            }
            finally { recognizer.Close(); }
        }
        catch (Exception ex)
        {
            Android.Util.Log.Warn("AMES-PDA-OCR", ex.Message);
            if (_closed || _result.Task.IsCompleted) return;
            ShowFocusedLine(null);
            _hint.Text = "Could not recognize text. Reopen the camera to try again.";
        }
    }

    private void ShowFocusedLine(RecognizedLine? line)
    {
        var previous = _guide.Line;
        _guide.Line = line;
        if (line is null)
        {
            _focusedCaptionLayer.IsVisible = false;
            return;
        }

        var box = FocusGuide.DisplayBounds(line.Bounds, (float)_overlay.Width, (float)_overlay.Height);
        AbsoluteLayout.SetLayoutBounds(_focusedCaptionBlock, new Rect(box.X, box.Y, box.Width, box.Height));
        if (previous?.Text != line.Text)
        {
            var part = line.Matches[0];
            var caption = new FormattedString();
            var codeMatched = AppendMatch(caption, part.PartNo, line.MatchedText, prefixOnly: true);
            if (HasDistinctName(part))
            {
                caption.Spans.Add(new Span { Text = " · ", TextColor = Colors.White });
                AppendMatch(caption, part.PartName, codeMatched ? "" : line.MatchedText);
            }
            if (line.Matches.Count > 1)
                caption.Spans.Add(new Span { Text = $" (+{line.Matches.Count - 1})", TextColor = Colors.White });
            _focusedCaption.FormattedText = caption;
        }
        _focusedCaptionLayer.IsVisible = true;
    }

    private static bool HasDistinctName(LocalLabelPart part) =>
        !string.IsNullOrWhiteSpace(part.PartName) && PdaPartText.Normalize(part.PartName) != PdaPartText.Normalize(part.PartNo);

    private static bool AppendMatch(FormattedString result, string text, string match, bool prefixOnly = false)
    {
        var (before, recognized, after) = PdaPartText.SplitMatch(text, match, prefixOnly);
        if (before.Length > 0) result.Spans.Add(new Span { Text = before, TextColor = Colors.White });
        if (recognized.Length > 0)
            result.Spans.Add(new Span { Text = recognized, TextColor = RecognizedTextColor, FontAttributes = FontAttributes.Bold });
        if (after.Length > 0) result.Spans.Add(new Span { Text = after, TextColor = Colors.White });
        return recognized.Length > 0;
    }

    private (string Text, RectF Bounds)? FindAimedLine(Text result, int frameWidth, int frameHeight)
    {
        var width = (float)_overlay.Width;
        var height = (float)_overlay.Height;
        if (width <= 0 || height <= 0) return null;

        (string Text, RectF Bounds)? best = null;
        var bestScore = (float.PositiveInfinity, float.PositiveInfinity);
        foreach (var line in result.TextBlocks.SelectMany(block => block.Lines))
        {
            using var box = line.BoundingBox;
            if (box is null || box.Width() <= 0 || box.Height() <= 0 || string.IsNullOrWhiteSpace(line.Text)) continue;
            var bounds = new RectF((float)box.Left / frameWidth, (float)box.Top / frameHeight,
                (float)box.Width() / frameWidth, (float)box.Height() / frameHeight);
            var score = AimScore(bounds, width, height);
            if (score is { } value && value.CompareTo(bestScore) < 0)
            {
                bestScore = value;
                best = (line.Text.Trim(), bounds);
            }
        }
        return best;
    }

    private static (float Edge, float Center)? AimScore(RectF bounds, float width, float height)
    {
        const float aimSlack = 8;
        var x = width / 2;
        var y = height / 2;
        var dx = Math.Max(0, Math.Max(bounds.Left * width - x, x - bounds.Right * width));
        var dy = Math.Max(0, Math.Max(bounds.Top * height - y, y - bounds.Bottom * height));
        if (dx > aimSlack || dy > aimSlack) return null;
        var cx = bounds.Center.X * width - x;
        var cy = bounds.Center.Y * height - y;
        return (dx * dx + dy * dy, cx * cx + cy * cy);
    }

    private Bitmap? GetPreviewFrame()
    {
        // CameraView hosts a compatible CameraX preview. Its bitmap already matches the on-screen framing.
        _nativePreview ??= FindPreview(_camera.Handler?.PlatformView as Android.Views.View);
        return _nativePreview?.PreviewStreamState?.Value?.Equals(PreviewView.StreamState.Streaming) == true
            ? _nativePreview.Bitmap
            : null;
    }

    private static PreviewView? FindPreview(Android.Views.View? view)
    {
        if (view is PreviewView preview) return preview;
        if (view is ViewGroup group)
            for (var i = 0; i < group.ChildCount; i++)
                if (FindPreview(group.GetChildAt(i)) is { } child) return child;
        return null;
    }

    private void FocusAt(Point point)
    {
        if (_nativePreview is not { Controller.CameraControl: { } control, MeteringPointFactory: { } factory } preview
            || _overlay.Width <= 0 || _overlay.Height <= 0) return;
        using var metering = factory.CreatePoint(
            (float)(point.X * preview.Width / _overlay.Width), (float)(point.Y * preview.Height / _overlay.Height));
        using var builder = new FocusMeteringAction.Builder(metering);
        using var action = builder.Build();
        using var request = control.StartFocusAndMetering(action);
    }

    private Border CreatePartBlock()
    {
        var close = new Button
        {
            Text = "×",
            FontSize = 20,
            Padding = 0,
            WidthRequest = 44,
            HeightRequest = 44,
            BackgroundColor = Colors.Transparent,
            TextColor = Colors.White,
        };
        SemanticProperties.SetDescription(close, "Close part matches");
        close.Clicked += (_, _) => ClosePartChoices();
        var header = new Grid { Padding = new Thickness(10, 0, 0, 0), ColumnDefinitions = { new(GridLength.Star), new(GridLength.Auto) } };
        _partBlockTitle.VerticalOptions = LayoutOptions.Center;
        header.Add(_partBlockTitle);
        header.Add(close, 1);

        _partChoices.ItemTemplate = new DataTemplate(() =>
        {
            var number = new Label { FontSize = 15, TextColor = Colors.White };
            var name = new Label { FontSize = 13, TextColor = Color.FromArgb("#E2E8F0"), MaxLines = 2, LineBreakMode = LineBreakMode.TailTruncation };
            var row = new VerticalStackLayout { Padding = new Thickness(10, 6), Spacing = 1, Children = { number, name } };
            row.BindingContextChanged += (_, _) =>
            {
                if (row.BindingContext is not PartChoice choice) return;
                var code = new FormattedString();
                var codeMatched = AppendMatch(code, choice.Part.PartNo, choice.MatchedText, prefixOnly: true);
                number.FormattedText = code;
                name.IsVisible = HasDistinctName(choice.Part);
                if (name.IsVisible)
                {
                    var partName = new FormattedString();
                    AppendMatch(partName, choice.Part.PartName, codeMatched ? "" : choice.MatchedText);
                    name.FormattedText = partName;
                }
            };
            return row;
        });
        _partChoices.SelectionChanged += async (_, e) =>
        {
            if (e.CurrentSelection.FirstOrDefault() is PartChoice choice) await FinishAsync(choice.Part.PartNo);
        };
        var body = new Grid { RowDefinitions = { new(GridLength.Auto), new(GridLength.Star) } };
        body.Add(header);
        body.Add(_partChoices, 0, 1);
        return new Border
        {
            Stroke = Color.FromArgb("#38BDF8"),
            StrokeShape = new Microsoft.Maui.Controls.Shapes.RoundRectangle { CornerRadius = 8 },
            BackgroundColor = Color.FromArgb("#F211243D"),
            Content = body,
        };
    }

    private void ShowPartChoices(RecognizedLine line)
    {
        var width = (float)_overlay.Width;
        var height = (float)_overlay.Height;
        var origin = FocusGuide.DisplayBounds(line.Bounds, width, height);
        var panelWidth = Math.Min(width, Math.Max(245, origin.Width));
        var panelHeight = Math.Min(height, 46 + Math.Min(line.Matches.Count, 3) * 62);
        AbsoluteLayout.SetLayoutBounds(_partBlock, new Rect(
            Math.Clamp(origin.Left, 0, width - panelWidth), Math.Clamp(origin.Top, 0, height - panelHeight),
            panelWidth, panelHeight));
        _partBlockTitle.Text = $"{line.Matches.Count} matches";
        _partChoices.ItemsSource = line.Matches.Select(part => new PartChoice(part, line.MatchedText)).ToList();
        _partResults.IsVisible = true;
    }

    private void ClosePartChoices()
    {
        _partResults.IsVisible = false;
        _partChoices.SelectedItem = null;
        _partChoices.ItemsSource = null;
    }

    private async Task FinishAsync(string? partNo)
    {
        if (_closed) return;
        _closed = true;
        _camera.CameraEnabled = false;
        try { await Navigation.PopModalAsync(); }
        finally { _result.TrySetResult(partNo); }
    }

    private sealed record RecognizedLine(string Text, string MatchedText, IReadOnlyList<LocalLabelPart> Matches, RectF Bounds);
    private sealed record PartChoice(LocalLabelPart Part, string MatchedText);

    private sealed class FocusGuide : IDrawable
    {
        public RecognizedLine? Line { get; set; }

        public RecognizedLine? LineAt(Point point, float width, float height)
        {
            if (Line is not { } line) return null;
            var box = DisplayBounds(line.Bounds, width, height);
            return box.Contains((float)point.X, (float)point.Y) ? line : null;
        }

        public static RectF DisplayBounds(RectF bounds, float width, float height)
        {
            var blockWidth = Math.Min(Math.Max(0, width - 8), Math.Max(270, bounds.Width * width + 12));
            var left = Math.Clamp(bounds.Center.X * width - blockWidth / 2, 0, width - blockWidth);
            var halfHeight = Math.Max(19, bounds.Height * height / 2 + 3);
            var top = Math.Clamp(bounds.Center.Y * height - halfHeight, 0, height);
            var bottom = Math.Clamp(bounds.Center.Y * height + halfHeight, top, height);
            return new RectF(left, top, blockWidth, bottom - top);
        }

        public void Draw(ICanvas canvas, RectF rect)
        {
            var center = rect.Height / 2;
            CameraScanPage.DrawCrosshair(canvas, rect.Width / 2, center, rect.Width * AimWidth / 2);
        }
    }
}

using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;

namespace RustCompanion.App;

/// <summary>Аватар игрока: фото, цветное кольцо статуса и бейдж над ним. Смена статуса анимируется (плавный переход цвета кольца и бейджа).</summary>
public partial class PlayerAvatar : UserControl
{
    public static readonly DependencyProperty AvatarUrlProperty = DependencyProperty.Register(nameof(AvatarUrl), typeof(string), typeof(PlayerAvatar),
        new PropertyMetadata(null, (d, _) => ((PlayerAvatar)d).UpdatePhoto()));
    public static readonly DependencyProperty BadgeTextProperty = DependencyProperty.Register(nameof(BadgeText), typeof(string), typeof(PlayerAvatar),
        new PropertyMetadata("", (d, _) => ((PlayerAvatar)d).UpdateText()));
    public static readonly DependencyProperty BadgeColorProperty = DependencyProperty.Register(nameof(BadgeColor), typeof(string), typeof(PlayerAvatar),
        new PropertyMetadata("#8A94A0", (d, e) => ((PlayerAvatar)d).UpdateColor(e.NewValue as string)));

    public string? AvatarUrl { get => (string?)GetValue(AvatarUrlProperty); set => SetValue(AvatarUrlProperty, value); }
    public string BadgeText { get => (string)GetValue(BadgeTextProperty); set => SetValue(BadgeTextProperty, value); }
    public string BadgeColor { get => (string)GetValue(BadgeColorProperty); set => SetValue(BadgeColorProperty, value); }

    private bool _colored;

    public PlayerAvatar() { InitializeComponent(); }

    private void UpdatePhoto() => PhotoBrush.ImageSource = AvatarConverter.Resolve(AvatarUrl);

    private void UpdateText()
    {
        BadgeLabel.Text = BadgeText ?? "";
        if (_colored && IsLoaded) BadgeHost.BeginAnimation(OpacityProperty, new DoubleAnimation(0.35, 1, TimeSpan.FromMilliseconds(320)));
    }

    private void UpdateColor(string? hex)
    {
        Color c;
        try { c = (Color)ColorConverter.ConvertFromString(hex ?? "#8A94A0"); }
        catch (FormatException) { return; }
        if (!_colored || !IsLoaded) { SetNow(c); _colored = true; return; }   // первое значение показывается сразу, без анимации
        Animate(RingBrush, c); Animate(BadgeBrush, c);
    }

    private void SetNow(Color c)
    {
        RingBrush.BeginAnimation(SolidColorBrush.ColorProperty, null); BadgeBrush.BeginAnimation(SolidColorBrush.ColorProperty, null);
        RingBrush.Color = c; BadgeBrush.Color = c;
    }

    private static void Animate(SolidColorBrush brush, Color to)
    {
        var anim = new ColorAnimation(to, TimeSpan.FromMilliseconds(450)) { EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseInOut } };
        // по завершении фиксируем итоговый цвет и снимаем анимацию, иначе она «держит» значение и следующие присваивания не действуют
        anim.Completed += (_, _) => { brush.BeginAnimation(SolidColorBrush.ColorProperty, null); brush.Color = to; };
        brush.BeginAnimation(SolidColorBrush.ColorProperty, anim);
    }
}

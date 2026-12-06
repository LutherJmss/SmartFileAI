using System;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Media.Animation;

namespace SmartFileAI.UI.Views;

public partial class SplashWindow : Window
{
    public SplashWindow()
    {
        InitializeComponent();
        Loaded += OnLoaded;
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        if (FindResource("IntroStoryboard") is Storyboard intro)
            intro.Begin(this);
    }

    public void UpdateStage(string status, double progressPercent)
    {
        StatusText.Text = status;
        var anim = new DoubleAnimation
        {
            To = Math.Clamp(progressPercent, 0, 100),
            Duration = TimeSpan.FromMilliseconds(220),
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
        };
        StartupProgress.BeginAnimation(System.Windows.Controls.Primitives.RangeBase.ValueProperty, anim);
    }

    public Task FadeOutAndCloseAsync()
    {
        var tcs = new TaskCompletionSource();
        if (FindResource("OutroStoryboard") is Storyboard outro)
        {
            var clone = outro.Clone();
            clone.Completed += (_, _) =>
            {
                Close();
                tcs.TrySetResult();
            };
            clone.Begin(this);
        }
        else
        {
            Close();
            tcs.TrySetResult();
        }
        return tcs.Task;
    }
}

using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace ChargePilot.App;

public partial class NumericStepper : System.Windows.Controls.UserControl
{
    public static readonly DependencyProperty ValueProperty = DependencyProperty.Register(
        nameof(Value),
        typeof(int),
        typeof(NumericStepper),
        new FrameworkPropertyMetadata(0, FrameworkPropertyMetadataOptions.BindsTwoWayByDefault));

    public static readonly DependencyProperty MinimumProperty = DependencyProperty.Register(
        nameof(Minimum),
        typeof(int),
        typeof(NumericStepper),
        new PropertyMetadata(0));

    public static readonly DependencyProperty MaximumProperty = DependencyProperty.Register(
        nameof(Maximum),
        typeof(int),
        typeof(NumericStepper),
        new PropertyMetadata(100));

    public static readonly DependencyProperty StepProperty = DependencyProperty.Register(
        nameof(Step),
        typeof(int),
        typeof(NumericStepper),
        new PropertyMetadata(1));

    public static readonly DependencyProperty SuffixProperty = DependencyProperty.Register(
        nameof(Suffix),
        typeof(string),
        typeof(NumericStepper),
        new PropertyMetadata(string.Empty));

    public static readonly DependencyProperty AccessibleNameProperty = DependencyProperty.Register(
        nameof(AccessibleName),
        typeof(string),
        typeof(NumericStepper),
        new PropertyMetadata("Numeric value"));

    public NumericStepper()
    {
        InitializeComponent();
    }

    public int Value { get => (int)GetValue(ValueProperty); set => SetValue(ValueProperty, value); }
    public int Minimum { get => (int)GetValue(MinimumProperty); set => SetValue(MinimumProperty, value); }
    public int Maximum { get => (int)GetValue(MaximumProperty); set => SetValue(MaximumProperty, value); }
    public int Step { get => (int)GetValue(StepProperty); set => SetValue(StepProperty, value); }
    public string Suffix { get => (string)GetValue(SuffixProperty); set => SetValue(SuffixProperty, value); }
    public string AccessibleName { get => (string)GetValue(AccessibleNameProperty); set => SetValue(AccessibleNameProperty, value); }

    private void Decrement_Click(object sender, RoutedEventArgs e) =>
        Value = Math.Clamp(Value - Math.Max(1, Step), Minimum, Maximum);

    private void Increment_Click(object sender, RoutedEventArgs e) =>
        Value = Math.Clamp(Value + Math.Max(1, Step), Minimum, Maximum);

    private void InputBox_PreviewKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key == Key.Up)
        {
            Value = Math.Clamp(Value + Math.Max(1, Step), Minimum, Maximum);
            e.Handled = true;
        }
        else if (e.Key == Key.Down)
        {
            Value = Math.Clamp(Value - Math.Max(1, Step), Minimum, Maximum);
            e.Handled = true;
        }
    }

    private void InputBox_LostFocus(object sender, RoutedEventArgs e)
    {
        if (int.TryParse(InputBox.Text, out int parsed))
        {
            Value = Math.Clamp(parsed, Minimum, Maximum);
        }
        else
        {
            InputBox.Text = Value.ToString(System.Globalization.CultureInfo.InvariantCulture);
        }
    }
}

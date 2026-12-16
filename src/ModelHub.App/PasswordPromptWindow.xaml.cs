using System;
using System.Windows;
using System.Windows.Input;

namespace ModelHub.App;

internal sealed partial class PasswordPromptWindow : Window
{
    private readonly Func<string?, bool> _verifyPassword;

    public PasswordPromptWindow(Func<string?, bool> verifyPassword)
    {
        ArgumentNullException.ThrowIfNull(verifyPassword);
        _verifyPassword = verifyPassword;
        InitializeComponent();
        Loaded += (_, _) => PasswordInput.Focus();
    }

    private void Unlock_Click(object sender, RoutedEventArgs e) => TryUnlock();

    private void Cancel_Click(object sender, RoutedEventArgs e)
    {
        DialogResult = false;
        Close();
    }

    private void PasswordInput_KeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            TryUnlock();
        }
    }

    private void TryUnlock()
    {
        if (_verifyPassword(PasswordInput.Password))
        {
            DialogResult = true;
            Close();
            return;
        }

        ErrorText.Text = "Incorrect password. Please try again.";
        ErrorText.Visibility = Visibility.Visible;
        PasswordInput.Clear();
        PasswordInput.Focus();
    }
}

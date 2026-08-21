using System;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;

namespace KioskBiz.Views
{
    public partial class PasswordDialog : Window
    {
        [DllImport("user32.dll")]
        private static extern bool SetForegroundWindow(IntPtr hWnd);

        private readonly string _correctPassword;
        public bool IsAuthenticated { get; private set; } = false;

        public PasswordDialog(string correctPassword)
        {
            InitializeComponent();
            _correctPassword = correctPassword;

            Loaded += PasswordDialog_Loaded;
        }

        private void PasswordDialog_Loaded(object sender, RoutedEventArgs e)
        {
            try
            {
                var handle = new WindowInteropHelper(this).Handle;
                if (handle != IntPtr.Zero)
                {
                    SetForegroundWindow(handle);
                }
            }
            catch { }

            Activate();
            Focus();
            TxtPassword.Focus();
            Keyboard.Focus(TxtPassword);
        }

        private void BtnUnlock_Click(object sender, RoutedEventArgs e)
        {
            VerifyPassword();
        }

        private void BtnCancel_Click(object sender, RoutedEventArgs e)
        {
            DialogResult = false;
            Close();
        }

        private void TxtPassword_KeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key == Key.Enter)
            {
                VerifyPassword();
            }
        }

        private void VerifyPassword()
        {
            if (TxtPassword.Password == _correctPassword)
            {
                IsAuthenticated = true;
                DialogResult = true;
                Close();
            }
            else
            {
                TxtError.Visibility = Visibility.Visible;
                TxtPassword.SelectAll();
                TxtPassword.Focus();
                Keyboard.Focus(TxtPassword);
            }
        }
    }
}

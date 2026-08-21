using System;
using Microsoft.Win32;

namespace KioskBiz.Services
{
    public class UsbSecurityHelper
    {
        private const string UsbStorKeyPath = @"SYSTEM\CurrentControlSet\Services\USBSTOR";

        public static bool IsUsbStorageBlocked()
        {
            try
            {
                using (RegistryKey key = Registry.LocalMachine.OpenSubKey(UsbStorKeyPath))
                {
                    if (key != null)
                    {
                        object val = key.GetValue("Start");
                        if (val != null && int.TryParse(val.ToString(), out int startVal))
                        {
                            return startVal == 4; // 4 = Disabled
                        }
                    }
                }
            }
            catch
            {
                // Registry read may require admin rights on HKLM
            }
            return false;
        }

        public static bool SetUsbStorageBlocked(bool block, out string errorMessage)
        {
            errorMessage = string.Empty;
            try
            {
                using (RegistryKey key = Registry.LocalMachine.OpenSubKey(UsbStorKeyPath, true))
                {
                    if (key != null)
                    {
                        // 4 = Disabled (Blocked), 3 = Enabled (Allowed)
                        key.SetValue("Start", block ? 4 : 3, RegistryValueKind.DWord);
                        return true;
                    }
                    else
                    {
                        errorMessage = "USBSTOR registry key not found.";
                    }
                }
            }
            catch (UnauthorizedAccessException)
            {
                errorMessage = "Administrator privilege required to modify USB storage registry settings. Run KioskBiz as Administrator to change this setting.";
            }
            catch (Exception ex)
            {
                errorMessage = ex.Message;
            }
            return false;
        }
    }
}

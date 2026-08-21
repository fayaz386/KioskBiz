using System;
using System.Collections.Generic;
using System.Linq;
using System.Printing;

namespace KioskBiz.Services
{
    public class PrinterInfo
    {
        public string Name { get; set; } = string.Empty;
        public bool IsDefault { get; set; }
        public bool IsNetwork { get; set; }
    }

    public class PrinterService
    {
        public List<PrinterInfo> GetInstalledPrinters()
        {
            var printers = new List<PrinterInfo>();
            try
            {
                var printServer = new LocalPrintServer();
                PrintQueue defaultQueue = null;
                try
                {
                    defaultQueue = LocalPrintServer.GetDefaultPrintQueue();
                }
                catch { }

                string defaultName = defaultQueue?.FullName ?? string.Empty;

                var queues = printServer.GetPrintQueues(new[] { 
                    EnumeratedPrintQueueTypes.Local, 
                    EnumeratedPrintQueueTypes.Connections 
                });

                foreach (var queue in queues)
                {
                    bool isDefault = !string.IsNullOrEmpty(defaultName) && 
                                     queue.FullName.Equals(defaultName, StringComparison.OrdinalIgnoreCase);
                    bool isNetwork = queue.IsShared || queue.FullName.StartsWith(@"\\");

                    printers.Add(new PrinterInfo
                    {
                        Name = queue.FullName,
                        IsDefault = isDefault,
                        IsNetwork = isNetwork
                    });
                }
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"Error enumerating printers: {ex.Message}");
            }
            return printers;
        }

        public string GetDefaultPrinterName()
        {
            try
            {
                var defaultQueue = LocalPrintServer.GetDefaultPrintQueue();
                return defaultQueue?.FullName ?? string.Empty;
            }
            catch
            {
                return string.Empty;
            }
        }
    }
}

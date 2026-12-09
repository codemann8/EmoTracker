using EmoTracker.Data;
using EmoTracker.Data.AutoTracking;
using EmoTracker.Data.Packages;
using Serilog;
using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace EmoTracker.Providers.PCI
{
    /// <summary>
    /// Lists PC processes and reads their memory through PCI. The user picks
    /// the process. A pack that sets <c>process_name</c>, or memory.json
    /// <c>processes</c> / <c>process</c>, limits the list to those
    /// executables. Each name is queried on its own and the results are
    /// combined. Reads are read-only. EmoTracker does not open the process
    /// itself.
    /// </summary>
    [AutoTrackingProvider]
    public sealed class PciProvider : AutoTrackingProviderBase, IProcessMemorySource
    {
        const int ScanIntervalMs = 2000;

        static readonly IReadOnlyList<GamePlatform> sSupportedPlatforms = new[] { GamePlatform.PC };
        static readonly IReadOnlyList<IProviderOption> EmptyOptions = Array.Empty<IProviderOption>();
        static readonly IReadOnlyList<IProviderOperation> EmptyOperations = Array.Empty<IProviderOperation>();

        readonly PciGateway mGateway = new PciGateway();
        readonly List<IAutoTrackingDevice> mAvailableDevices = new List<IAutoTrackingDevice>();
        IAutoTrackingDevice mDefaultDevice;
        Timer mScanTimer;
        bool mScanning;
        // True from Start until Stop. While set, the provider keeps looking for the
        // attached process and connects it, even if the first attempt found none.
        volatile bool mArmed;
        readonly SemaphoreSlim mRefreshLock = new SemaphoreSlim(1, 1);
        readonly List<string> mProcessFilters = new List<string>();
        string mDefaultModule;
        EventHandler<bool> mConnectionStatusChanged;
        EventHandler mAvailableDevicesChanged;

        public override string UID
        {
            get { return "pci"; }
        }

        public override string DisplayName
        {
            get { return "PCI"; }
        }

        public override IReadOnlyList<GamePlatform> SupportedPlatforms
        {
            get { return sSupportedPlatforms; }
        }

        public override IReadOnlyList<IAutoTrackingDevice> AvailableDevices
        {
            get { return mAvailableDevices; }
        }

        public override IReadOnlyList<IProviderOption> Options
        {
            get { return EmptyOptions; }
        }

        public override IReadOnlyList<IProviderOperation> Operations
        {
            get { return EmptyOperations; }
        }

        public IProcessMemory ProcessMemory
        {
            get { return mDefaultDevice as IProcessMemory; }
        }

        public override IAutoTrackingDevice DefaultDevice
        {
            get { return mDefaultDevice; }
            set
            {
                if (mDefaultDevice != null)
                    mDefaultDevice.ConnectionStatusChanged -= OnDeviceConnectionStatusChanged;

                mDefaultDevice = value;
                if (mDefaultDevice is PciDevice device)
                    device.DefaultModule = mDefaultModule;

                if (mDefaultDevice != null)
                    mDefaultDevice.ConnectionStatusChanged += OnDeviceConnectionStatusChanged;
            }
        }

        public override bool IsConnected
        {
            get { return mDefaultDevice != null && mDefaultDevice.IsConnected; }
        }

        // PCI can be running with nothing attached. Start still works then: the
        // provider reports not connected (yellow) until the user attaches a process.
        public override bool CanConnectWithoutDevice
        {
            get { return true; }
        }

        public override event EventHandler<bool> ConnectionStatusChanged
        {
            add { mConnectionStatusChanged += value; }
            remove { mConnectionStatusChanged -= value; }
        }

        public override event EventHandler AvailableDevicesChanged
        {
            add { mAvailableDevicesChanged += value; }
            remove { mAvailableDevicesChanged -= value; }
        }

        /// <summary>
        /// Copies the pack's executable names and default module onto this
        /// provider. Called when the autotracker builds the provider list
        /// for a loaded pack. Several names are listed separately and merged.
        /// </summary>
        public void ApplyPack(IGamePackage pack)
        {
            mProcessFilters.Clear();
            IReadOnlyList<string> names = pack?.ProcessNames;
            if (names != null)
            {
                for (int i = 0; i < names.Count; i++)
                    AddProcessFilter(names[i]);
            }

            if (mProcessFilters.Count == 0)
                AddProcessFilter(pack?.ProcessName);

            mDefaultModule = pack?.MemoryMap?.Module;
            for (int i = 0; i < mAvailableDevices.Count; i++)
            {
                if (mAvailableDevices[i] is PciDevice device)
                    device.DefaultModule = mDefaultModule;
            }
        }

        public override async Task ConnectAsync()
        {
            mArmed = true;
            EnsureScanTimer();

            // Nothing attached (or PCI not answering yet) is not an error. Stay armed
            // and the scan connects as soon as a process is attached.
            if (mDefaultDevice == null)
            {
                await RefreshDevicesAsync().ConfigureAwait(false);
                PickDefaultDevice();
            }

            if (mDefaultDevice != null)
                await mDefaultDevice.ConnectAsync().ConfigureAwait(false);
        }

        public override async Task DisconnectAsync()
        {
            mArmed = false;
            if (mDefaultDevice != null)
                await mDefaultDevice.DisconnectAsync().ConfigureAwait(false);
        }

        void OnDeviceConnectionStatusChanged(object sender, bool connected)
        {
            mConnectionStatusChanged?.Invoke(this, connected);
        }

        void OnScanTimerElapsed(object state)
        {
            _ = ScanAndSwapAsync();
        }

        async Task ScanAndSwapAsync()
        {
            if (mScanning)
                return;

            mScanning = true;
            try
            {
                await RefreshDevicesAsync().ConfigureAwait(false);

                if (mDefaultDevice != null && !mAvailableDevices.Contains(mDefaultDevice))
                {
                    bool wasConnected = mDefaultDevice.IsConnected;
                    IAutoTrackingDevice dead = mDefaultDevice;
                    await dead.DisconnectAsync().ConfigureAwait(false);

                    if (mAvailableDevices.Count == 1)
                        DefaultDevice = mAvailableDevices[0];
                    else
                        DefaultDevice = null;

                    if (wasConnected && mDefaultDevice != null)
                        await mDefaultDevice.ConnectAsync().ConfigureAwait(false);

                    mConnectionStatusChanged?.Invoke(this, mDefaultDevice != null && mDefaultDevice.IsConnected);
                }

                // Started earlier, but no process was attached or the attach did not
                // finish. Pick the process up now and connect it, and retry a connect
                // that failed, so Start never needs to be pressed again.
                if (mArmed)
                {
                    PickDefaultDevice();
                    IAutoTrackingDevice device = mDefaultDevice;
                    if (device != null && !device.IsConnected)
                        await device.ConnectAsync().ConfigureAwait(false);
                }
            }
            finally
            {
                mScanning = false;
            }
        }

        public override async Task RefreshDevicesAsync()
        {
            // The scan timer, Start, and the reconnect timer can all refresh at once.
            await mRefreshLock.WaitAsync().ConfigureAwait(false);
            try
            {
                await RefreshDevicesCoreAsync().ConfigureAwait(false);
            }
            finally
            {
                mRefreshLock.Release();
            }
        }

        async Task RefreshDevicesCoreAsync()
        {
            bool filtered = mProcessFilters.Count > 0;
            List<PciListedProcess> found = await ListFilteredAsync().ConfigureAwait(false);
            if (found == null)
            {
                if (mAvailableDevices.Count > 0)
                {
                    mAvailableDevices.Clear();
                    mAvailableDevicesChanged?.Invoke(this, EventArgs.Empty);
                }

                EnsureScanTimer();
                return;
            }

            if (filtered)
                KeepWindowedCopies(found);

            bool changed = false;
            var foundIds = new HashSet<string>(StringComparer.Ordinal);
            for (int i = 0; i < found.Count; i++)
                foundIds.Add(found[i].Pid.ToString());

            for (int i = mAvailableDevices.Count - 1; i >= 0; i--)
            {
                if (foundIds.Contains(mAvailableDevices[i].Id))
                    continue;

                mAvailableDevices.RemoveAt(i);
                changed = true;
            }

            var existing = new HashSet<string>(StringComparer.Ordinal);
            for (int i = 0; i < mAvailableDevices.Count; i++)
                existing.Add(mAvailableDevices[i].Id);

            for (int i = 0; i < found.Count; i++)
            {
                string id = found[i].Pid.ToString();
                if (existing.Contains(id))
                    continue;

                mAvailableDevices.Add(new PciDevice(mGateway, found[i].Pid, FormatName(found[i]), mDefaultModule));
                changed = true;
            }

            EnsureScanTimer();
            if (changed)
                mAvailableDevicesChanged?.Invoke(this, EventArgs.Empty);
        }

        public override void Dispose()
        {
            mArmed = false;
            if (mScanTimer != null)
            {
                mScanTimer.Dispose();
                mScanTimer = null;
            }

            if (mDefaultDevice != null)
            {
                mDefaultDevice.ConnectionStatusChanged -= OnDeviceConnectionStatusChanged;
                mDefaultDevice = null;
            }

            base.Dispose();
            mGateway.Dispose();
        }

        void AddProcessFilter(string name)
        {
            if (string.IsNullOrWhiteSpace(name))
                return;

            name = name.Trim();
            for (int i = 0; i < mProcessFilters.Count; i++)
            {
                if (string.Equals(mProcessFilters[i], name, StringComparison.OrdinalIgnoreCase))
                    return;
            }

            mProcessFilters.Add(name);
        }

        async Task<List<PciListedProcess>> ListFilteredAsync()
        {
            if (mProcessFilters.Count == 0)
                return await mGateway.ListAsync(null, true).ConfigureAwait(false);

            var merged = new List<PciListedProcess>();
            var seen = new HashSet<int>();
            for (int i = 0; i < mProcessFilters.Count; i++)
            {
                List<PciListedProcess> part = await mGateway.ListAsync(mProcessFilters[i], false).ConfigureAwait(false);
                if (part == null)
                    return null;

                for (int j = 0; j < part.Count; j++)
                {
                    if (!seen.Add(part[j].Pid))
                        continue;

                    merged.Add(part[j]);
                }
            }

            return merged;
        }

        void PickDefaultDevice()
        {
            if (mDefaultDevice != null)
                return;

            IAutoTrackingDevice first = null;
            try
            {
                if (mAvailableDevices.Count > 0)
                    first = mAvailableDevices[0];
            }
            catch (ArgumentOutOfRangeException)
            {
                // The list changed while it was read. The next scan tries again.
            }

            if (first != null && mDefaultDevice == null)
                DefaultDevice = first;
        }

        void EnsureScanTimer()
        {
            if (mScanTimer == null)
                mScanTimer = new Timer(OnScanTimerElapsed, null, ScanIntervalMs, ScanIntervalMs);
        }

        /// <summary>
        /// A second copy can keep running after its window is gone. That
        /// copy still has the old save, and attaching to it marks every
        /// item collected. When one match has a window, ignore the copies
        /// that do not.
        /// </summary>
        static void KeepWindowedCopies(List<PciListedProcess> found)
        {
            bool anyWindow = false;
            for (int i = 0; i < found.Count; i++)
            {
                if (found[i].HasWindow)
                    anyWindow = true;
            }

            if (!anyWindow)
                return;

            for (int i = found.Count - 1; i >= 0; i--)
            {
                if (found[i].HasWindow)
                    continue;

                found.RemoveAt(i);
            }
        }

        static string FormatName(PciListedProcess process)
        {
            string name = Path.GetFileNameWithoutExtension(process.Executable);
            if (string.IsNullOrEmpty(name))
                name = process.Executable;
            if (string.IsNullOrEmpty(name))
                name = "process";

            if (string.IsNullOrWhiteSpace(process.WindowTitle))
                return name + " (" + process.Pid + ")";

            return name + " (" + process.Pid + ") - " + process.WindowTitle;
        }
    }
}

using EmoTracker.Data;
using EmoTracker.Data.AutoTracking;
using EmoTracker.Data.Packages;
using Serilog;
using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace EmoTracker.Providers.PC
{
    /// <summary>
    /// Lists PC processes and reads their memory through SNI. The user picks
    /// the process. A pack that sets <c>process_name</c>, or memory.json
    /// <c>processes</c> / <c>process</c>, limits the list to those
    /// executables. Each name is queried on its own and the results are
    /// combined. Reads are read-only. EmoTracker does not open the process
    /// itself.
    /// </summary>
    [AutoTrackingProvider]
    public sealed class PcProcessProvider : AutoTrackingProviderBase, IProcessMemorySource
    {
        const int ScanIntervalMs = 2000;

        static readonly IReadOnlyList<GamePlatform> sSupportedPlatforms = new[] { GamePlatform.PC };
        static readonly IReadOnlyList<IProviderOption> EmptyOptions = Array.Empty<IProviderOption>();
        static readonly IReadOnlyList<IProviderOperation> EmptyOperations = Array.Empty<IProviderOperation>();

        readonly PcGateway mGateway = new PcGateway();
        readonly List<IAutoTrackingDevice> mAvailableDevices = new List<IAutoTrackingDevice>();
        IAutoTrackingDevice mDefaultDevice;
        Timer mScanTimer;
        bool mScanning;
        readonly List<string> mProcessFilters = new List<string>();
        string mDefaultModule;
        EventHandler<bool> mConnectionStatusChanged;
        EventHandler mAvailableDevicesChanged;

        public override string UID
        {
            get { return "pc"; }
        }

        public override string DisplayName
        {
            get { return "PC"; }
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
                if (mDefaultDevice is PcProcessDevice device)
                    device.DefaultModule = mDefaultModule;

                if (mDefaultDevice != null)
                    mDefaultDevice.ConnectionStatusChanged += OnDeviceConnectionStatusChanged;
            }
        }

        public override bool IsConnected
        {
            get { return mDefaultDevice != null && mDefaultDevice.IsConnected; }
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
                if (mAvailableDevices[i] is PcProcessDevice device)
                    device.DefaultModule = mDefaultModule;
            }
        }

        public override async Task ConnectAsync()
        {
            if (mDefaultDevice != null)
                await mDefaultDevice.ConnectAsync().ConfigureAwait(false);

            if (mScanTimer == null)
                mScanTimer = new Timer(OnScanTimerElapsed, null, ScanIntervalMs, ScanIntervalMs);
        }

        public override async Task DisconnectAsync()
        {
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
            }
            finally
            {
                mScanning = false;
            }
        }

        public override async Task RefreshDevicesAsync()
        {
            bool filtered = mProcessFilters.Count > 0;
            List<PcListedProcess> found = await ListFilteredAsync().ConfigureAwait(false);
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

                mAvailableDevices.Add(new PcProcessDevice(mGateway, found[i].Pid, FormatName(found[i]), mDefaultModule));
                changed = true;
            }

            EnsureScanTimer();
            if (changed)
                mAvailableDevicesChanged?.Invoke(this, EventArgs.Empty);
        }

        public override void Dispose()
        {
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

        async Task<List<PcListedProcess>> ListFilteredAsync()
        {
            if (mProcessFilters.Count == 0)
                return await mGateway.ListAsync(null, true).ConfigureAwait(false);

            var merged = new List<PcListedProcess>();
            var seen = new HashSet<int>();
            for (int i = 0; i < mProcessFilters.Count; i++)
            {
                List<PcListedProcess> part = await mGateway.ListAsync(mProcessFilters[i], false).ConfigureAwait(false);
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
        static void KeepWindowedCopies(List<PcListedProcess> found)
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

        static string FormatName(PcListedProcess process)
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

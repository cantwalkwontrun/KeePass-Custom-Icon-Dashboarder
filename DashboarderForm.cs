/*
 CustomIconDashboarder - KeePass Plugin to get some information and 
  manage custom icons

 Copyright (C) 2019 Jareth Lomson <jareth.lomson@gmail.com>
 
 This program is free software; you can redistribute it and/or modify
  it under the terms of the GNU General Public License as published by
  the Free Software Foundation; either version 2 of the License, or
  (at your option) any later version.

  This program is distributed in the hope that it will be useful,
  but WITHOUT ANY WARRANTY; without even the implied warranty of
  MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE.  See the
  GNU General Public License for more details.

  You should have received a copy of the GNU General Public License
  along with this program; if not, write to the Free Software
  Foundation, Inc., 51 Franklin St, Fifth Floor, Boston, MA  02110-1301  USA
*/
using KeePass.Forms;
using KeePass.Plugins;
using KeePass.UI;
using KeePassLib;
using LomsonLib.UI;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Threading;
using System.Windows.Forms;

namespace CustomIconDashboarderPlugin
{
    /// <summary>
    /// Description of CustomIconListing.
    /// </summary>
    public partial class DashboarderForm : Form, IGwmWindow
    {
        // Applied changes already belong to the database. Unfinished downloads
        // can be discarded just as they are when the user closes the dashboard.
        public bool CanCloseWithoutDataLoss { get { return true; } }

        private IPluginHost m_PluginHost;
        private IconStatsHandler m_iconCounter;
        private Dictionary<int, PwCustomIcon> m_iconIndexer;
        private Dictionary<PwUuid, IconChooser> m_iconChooserIndexerFromIcon;
        private Dictionary<PwEntry, IconChooser> m_iconChooserIndexerFromEntry;
        private List<Image> m_stdIcons;

        private Object lckIconChooserIndexerFromEntry = new Object(); // Lock
        private Object lckIconChooserIndexerFromIcon = new Object();  // Lock

        private ListViewLayoutManager  m_lvIconsColumnSorter;
        private ListViewLayoutManager  m_lvGroupsColumnSorter;
        private ListViewLayoutManager m_lvUsedEntriesColumnSorter;
        private ListViewLayoutManager  m_lvDownloadResultColumnSorter;
        private ListViewLayoutManager  m_lvAllEntriesColumnSorter;

        enum BatchStatusType : byte { Stopped = 0, InProgress, Stopping };
        private volatile int nbActiveThread;
        private volatile int nbCreatedThread;
        private volatile int nbThreadToBeLaunched;
        private volatile BatchStatusType batchStatus = BatchStatusType.Stopped;
        private readonly Object lckThreadStatus = new object(); // Lock
        private readonly Object lckBatchStatus = new object();  // Lock


        private KPCIDConfig m_kpcidConfig;

        private bool notifyModificationWhenCompletedLastThread;

        private IconChooser CurrentIconChooser { get; set; }

        #region Initialization & Dispose
        public DashboarderForm(IPluginHost pluginHost)
        {

            //
            // The InitializeComponent() call is required for Windows Forms designer support.
            //
            InitializeComponent();
            this.spc_mainSplitter.Panel2MinSize = 200; //bug if this properties is given in the designer


            m_PluginHost = pluginHost;
            m_database = pluginHost.Database;
            m_databaseRoot = m_database.RootGroup;
            m_uiThreadId = Thread.CurrentThread.ManagedThreadId;
            m_uiContext = SynchronizationContext.Current ?? new WindowsFormsSynchronizationContext();
            if (m_PluginHost.MainWindow != null) this.Icon = m_PluginHost.MainWindow.Icon;
            this.CurrentIconChooser = null;
            this.m_kpcidConfig = new KPCIDConfig(pluginHost);
            ConfigureDashboardLayout();

        }

        private bool m_windowRegistered;

        private void RegisterWindow()
        {
            if (m_windowRegistered) return;
            m_windowRegistered = true;
            GlobalWindowManager.AddWindow(this, this);
        }

        private void UnregisterWindow()
        {
            if (!m_windowRegistered) return;
            m_windowRegistered = false;
            GlobalWindowManager.RemoveWindow(this);
        }

        private sealed class DashboardMessage : Form, IGwmWindow
        {
            private bool registered;
            public bool CanCloseWithoutDataLoss { get { return true; } }

            protected override void OnLoad(EventArgs e)
            {
                if (!registered)
                {
                    registered = true;
                    GlobalWindowManager.AddWindow(this, this);
                }
                base.OnLoad(e);
            }

            private void Unregister()
            {
                if (!registered) return;
                registered = false;
                GlobalWindowManager.RemoveWindow(this);
            }

            protected override void OnFormClosed(FormClosedEventArgs e)
            {
                Unregister();
                base.OnFormClosed(e);
            }

            protected override void Dispose(bool disposing)
            {
                if (disposing) Unregister();
                base.Dispose(disposing);
            }
        }

        private DialogResult ShowDashboardMessage(string message, bool repair)
        {
            if (!IsCurrentDatabase()) return DialogResult.Cancel;
            using (var dialog = new DashboardMessage { Text = repair ? "Repair missing custom icons" : "Custom Icon Dashboard",
                StartPosition = FormStartPosition.CenterParent, ShowInTaskbar = false, MinimizeBox = false,
                Font = Font, Icon = Icon, Padding = new Padding(D(14)), MinimumSize = new Size(D(320), D(170)) })
            {
                var body = new TextBox { Multiline = true, ReadOnly = true, Text = message, Dock = DockStyle.Fill,
                    ScrollBars = ScrollBars.Vertical, AccessibleName = dialog.Text };
                var buttons = new FlowLayoutPanel { AutoSize = true, Dock = DockStyle.Bottom,
                    FlowDirection = FlowDirection.RightToLeft, Padding = new Padding(0, D(10), 0, 0) };
                var cancel = new Button { AutoSize = true, Text = repair ? "Cancel" : "Close", DialogResult = DialogResult.Cancel };
                buttons.Controls.Add(cancel);
                if (repair) buttons.Controls.Add(new Button { AutoSize = true, Text = "Repair icons", DialogResult = DialogResult.Yes });
                dialog.Controls.Add(body);
                dialog.Controls.Add(buttons);
                dialog.CancelButton = cancel;
                dialog.ActiveControl = cancel;
                dialog.ClientSize = new Size(D(490), D(repair ? 300 : 160));
                return dialog.ShowDialog(this);
            }
        }

        private void OnFormLoad(object sender, EventArgs e)
        {
            Debug.Assert(m_PluginHost != null); if(m_PluginHost == null) throw new InvalidOperationException();

            // Use the active KeePass theme before the dashboard is displayed.
            RegisterWindow();
            if (!IsCurrentDatabase()) return;
            BestIconFinder.InitClass();
            InitEx();
            if (!IsCurrentDatabase()) return;
            cbo_iconActionSelector.SelectedIndex = 0;
            cbo_entryActionSelector.SelectedIndex = 0;
            m_stdIcons = CompatibilityManager.GetHighDefinitionStandardIcons(m_PluginHost, 128, 128);
            
        }

        private void InitEx()
        {
            m_iconChooserIndexerFromIcon = new Dictionary<PwUuid, IconChooser>();
            m_iconChooserIndexerFromEntry = new Dictionary<PwEntry, IconChooser>();
            BuildCustomIconListView();
            BuildEntriesListViews();
            BuildUsageListViews();
            ResetDashboard();
            if (!IsCurrentDatabase()) return;

            LoadSizeAndPosition();
            RemoveDebugTabAccordingToGlobalDebugLevel();

        }

        private bool resetDashboardInProgress = false;
        private readonly object lckResetDashboardInProgress = new object();
        private void ResetDashboard() {
            if (!IsCurrentDatabase()) return;

            bool resetInProgress;
            lock (lckResetDashboardInProgress)
            {
                resetInProgress = resetDashboardInProgress;
                if (!resetDashboardInProgress)
                {
                    resetDashboardInProgress = true;
                }
            }
            if (!resetInProgress)
            {
                try
                {
                    ResetThreadManagement(0);
                    ResetAllIconDashboard();
                    if (!IsCurrentDatabase()) return;
                    m_lvUsedEntries.Items.Clear();
                    m_lvUsedGroups.Items.Clear();
                }
                finally { lock (lckResetDashboardInProgress) resetDashboardInProgress = false; }
            }
            
        }

        private void CleanUpEx()
        {
            ReleaseDashboardResources();
            // Detach event handlers
            m_lvViewIcon.SmallImageList = null;
            m_lvAllEntries.SmallImageList = null;
            m_iconCounter = null;
        }

        private void LoadSizeAndPosition()
        {
            RestoreReadableWindow();
            FitAllColumns();
        }

        private void RecordSizeAndPosition()
        {
            m_kpcidConfig.DashboardState = this.WindowState == FormWindowState.Maximized
                ? FormWindowState.Maximized
                : FormWindowState.Normal;

            if ( this.WindowState==FormWindowState.Normal ) {
                m_kpcidConfig.DashboardPosition =
                    new KPCIDConfig.Size(
                        this.DesktopBounds.Left, this.DesktopBounds.Top);

                m_kpcidConfig.DashboardSize =
                    new KPCIDConfig.Size(
                        this.DesktopBounds.Width, this.DesktopBounds.Height );
            }
            else {
                m_kpcidConfig.DashboardPosition =
                    new KPCIDConfig.Size(
                        this.RestoreBounds.Left, this.RestoreBounds.Top);

                m_kpcidConfig.DashboardSize =
                    new KPCIDConfig.Size(
                        this.RestoreBounds.Width, this.RestoreBounds.Height );
            }

            // TODO - Record RestoreBounds property if maximized
            //http://stackoverflow.com/questions/92540/save-and-restore-form-position-and-size
        }

        private void RemoveDebugTabAccordingToGlobalDebugLevel()
        {
            if (m_kpcidConfig.DebugLevel == 0)
            {
                this.tco_right.TabPages.Remove(tpa_Debug);
            }
        }

        private void OnFormClosing(object sender, FormClosingEventArgs e)
        {
            // Close immediately. Pending download results are discarded by RunOnUi;
            // do not block KeePass or pump a nested message loop while holding locks.
            m_closing = true;
            m_pendingWorkers.Clear();
            m_batchCancelled = true;
            batchStatus = BatchStatusType.Stopping;
        }

        private void OnFormClosed(object sender, FormClosedEventArgs e)
        {
            try
            {
                CleanUpEx();
                RecordSizeAndPosition();
            }
            finally { UnregisterWindow(); }
        }

        #endregion

        #region Thread Management

        private void ResetThreadManagement(int nbToBeLaunched)
        {
            lock (lckThreadStatus)
            {
                m_pendingWorkers.Clear();
                m_batchGeneration++;
                m_batchCancelled = false;
                m_failedWorkers = 0;
                if (nbToBeLaunched > 0) m_lastOperationSummary = null;
                batchStatus = nbToBeLaunched > 0 ? BatchStatusType.InProgress : BatchStatusType.Stopped;
                nbCreatedThread = 0;
                nbActiveThread = 0;
                nbThreadToBeLaunched = nbToBeLaunched;
                UpdateThreadStatus();
            }
        }

        private void InitiateThreadStopping()
        {
            lock (lckThreadStatus)
            {
                m_batchCancelled = true;
                batchStatus = BatchStatusType.Stopping;
                CancelActiveDownloads();
                var pendingEntries = new List<PwEntry>();
                foreach (var pair in m_iconChooserIndexerFromEntry) if (pair.Value == null) pendingEntries.Add(pair.Key);
                foreach (var entry in pendingEntries) m_iconChooserIndexerFromEntry.Remove(entry);
                var pendingIcons = new List<PwUuid>();
                foreach (var pair in m_iconChooserIndexerFromIcon) if (pair.Value == null) pendingIcons.Add(pair.Key);
                foreach (var icon in pendingIcons) m_iconChooserIndexerFromIcon.Remove(icon);
                m_pendingWorkers.Clear();
                nbThreadToBeLaunched = nbCreatedThread;
                UpdateThreadStatus();
            }
           
        }

        private delegate void UpdateNbThreadCallBack(int newValue);

        private void UpdateNbThread(int newValue)
        {
            if (this.m_lvAllEntries.InvokeRequired)
            {
                var dd = new UpdateNbThreadCallBack(UpdateNbThread);
                this.Invoke(dd, new object[] { newValue });
            }
            else
            {
                lock (lckThreadStatus)
                {
                    if (newValue > 0) { nbActiveThread += 1; nbCreatedThread += 1; }
                    else { nbActiveThread -= 1; }
                    UpdateThreadStatus();
                    UpdateStartAndStopButtons();
                }
            }
        }

        private void UpdateThreadStatus()
        {
            string status;
            bool neededNotifyDatabaseModificationAndUpdateMainForm = false;
            bool neededResetDashboard = false;
            lock (lckBatchStatus)
            {
                if (batchStatus == BatchStatusType.Stopping)
                {
                    if (nbActiveThread > 0)
                    {
                        status = "Stopping";
                    }
                    else
                    {
                        status = "Stopped"; batchStatus = BatchStatusType.Stopped;
                    }
                }
                else
                {
                    if (nbActiveThread > 0 || nbCreatedThread < nbThreadToBeLaunched)
                    {
                        status = "In Progress"; batchStatus = BatchStatusType.InProgress;
                    }
                    else
                    {
                        status = "Complete"; batchStatus = BatchStatusType.Stopped;
                    }
                }


                int completed = Math.Max(0, nbCreatedThread - nbActiveThread);
                if (nbThreadToBeLaunched == 0)
                    lbl_status.Text = m_lastOperationSummary ?? "Ready \u00B7 Select icons or entries to begin";
                else
                {
                    string progress = status == "In Progress"
                        ? "Downloading \u00B7 " + completed + " of " + nbThreadToBeLaunched + " completed \u00B7 " + nbActiveThread + " active"
                        : status + " \u00B7 " + completed + " items completed";
                    if (m_failedWorkers > 0) progress += " \u00B7 " + m_failedWorkers + " failed";
                    lbl_status.Text = progress;
                    if (batchStatus == BatchStatusType.Stopped) m_lastOperationSummary = progress;
                }

                if ((batchStatus == BatchStatusType.Stopped) && (notifyModificationWhenCompletedLastThread) 
                    && (nbCreatedThread >= nbThreadToBeLaunched))
                {
                    neededNotifyDatabaseModificationAndUpdateMainForm = true;
                    neededResetDashboard = true;
                    notifyModificationWhenCompletedLastThread = false;
                }


            }
            if (neededNotifyDatabaseModificationAndUpdateMainForm)
            {
                NotifyDatabaseModificationAndUpdateMainForm();
            }
            if (neededResetDashboard) {
                ResetDashboard();
            }
            
        }



        private void Btn_stopEntryAction_Click(object sender, EventArgs e)
        {
            InitiateThreadStopping();           
        }
        
        private void Btn_stopIconAction_Click(object sender, EventArgs e)
        {
            InitiateThreadStopping();
        }
        #endregion

        #region Common actions

        private void ResetAllIconDashboard() {
            m_lvViewIcon.Items.Clear();
            m_lvAllEntries.Items.Clear();
            OfferMissingIconRepair();
            if (!IsCurrentDatabase()) return;
            m_iconCounter = new IconStatsHandler();
            m_iconCounter.Initialize(m_database);
            CreateCustomIconList();
            CreateAllEntriesList();
            m_lvIconsColumnSorter.UpdateCheckAllCheckBox(false);
            m_lvAllEntriesColumnSorter.UpdateCheckAllCheckBox(false);
        }

        private void BuildUsageListViews() {
            // List View Used Entries
            m_lvUsedEntries.Columns.Add( Resource.hdr_titleEntry, 85 );
            m_lvUsedEntries.Columns.Add( Resource.hdr_userName, 85);
            m_lvUsedEntries.Columns.Add( Resource.hdr_url, 140);
            m_lvUsedEntries.Columns.Add( Resource.hdr_groupName, 140);

            m_lvUsedEntriesColumnSorter = new ListViewLayoutManager();
            m_lvUsedEntriesColumnSorter.AddColumnComparer(0, new LomsonLib.UI.StringComparer(false,true) );
            m_lvUsedEntriesColumnSorter.AddColumnComparer(1, new LomsonLib.UI.StringComparer(false,true) );
            m_lvUsedEntriesColumnSorter.AddColumnComparer(2, new LomsonLib.UI.StringComparer(false,true) );
            m_lvUsedEntriesColumnSorter.AddColumnComparer(3, new LomsonLib.UI.StringComparer(false,true) );

            m_lvUsedEntriesColumnSorter.AddDefaultSortedColumn(2,false);
            m_lvUsedEntriesColumnSorter.AddDefaultSortedColumn(0,false);
            m_lvUsedEntriesColumnSorter.AddDefaultSortedColumn(1,false);

            m_lvUsedEntriesColumnSorter.AutoWidthColumn = false;

            m_lvUsedEntriesColumnSorter.ApplyToListView( this.m_lvUsedEntries );

            // List View Used Group
            m_lvUsedGroups.Columns.Add( Resource.hdr_groupName, 130 );
            m_lvUsedGroups.Columns.Add( Resource.hdr_fullPath, 230 );

            m_lvGroupsColumnSorter = new ListViewLayoutManager();
            m_lvGroupsColumnSorter.AddColumnComparer(0, new LomsonLib.UI.StringComparer(false,true) );
            m_lvGroupsColumnSorter.AddColumnComparer(1, new LomsonLib.UI.StringComparer(false,true) );
            m_lvGroupsColumnSorter.AddDefaultSortedColumn(1,false);

            m_lvGroupsColumnSorter.AutoWidthColumn = false;

            m_lvGroupsColumnSorter.ApplyToListView( this.m_lvUsedGroups);

            // List DownloadResult
            m_lvDownloadResult.Columns.Add("id", 40);
            m_lvDownloadResult.Columns.Add("Size", 40);
            m_lvDownloadResult.Columns.Add("URL", 150, HorizontalAlignment.Left );

            m_lvDownloadResultColumnSorter = new ListViewLayoutManager();
            m_lvDownloadResultColumnSorter.AddColumnComparer(0, new IntegerAsStringComparer(false) );
            m_lvDownloadResultColumnSorter.AddColumnComparer(1, new SizeComparer(false) );
            m_lvDownloadResultColumnSorter.AddColumnComparer(2, new LomsonLib.UI.StringComparer(false,true) );

            m_lvDownloadResultColumnSorter.AutoWidthColumn = false;
            m_lvDownloadResultColumnSorter.AddDefaultSortedColumn(0,false);
            m_lvDownloadResultColumnSorter.ApplyToListView(m_lvDownloadResult);
        }

        private bool CanStartAction()
        {
            return IsCurrentDatabase() && batchStatus == BatchStatusType.Stopped &&
                nbActiveThread == 0 && m_scheduledWorkers == 0 && m_pendingWorkers.Count == 0;
        }

        private bool TryBeginBatch(ListView list)
        {
            if (!CanStartAction() || list.CheckedItems.Count == 0) return false;
            ResetThreadManagement(list.CheckedItems.Count);
            UpdateStartAndStopButtons();
            return true;
        }

        private void UpdateStartAndStopButtons()
        {
            bool idle = CanStartAction();
            btn_performEntryAction.Enabled = idle && cbo_entryActionSelector.SelectedIndex > 0 && m_lvAllEntries.CheckedItems.Count > 0;
            btn_performIconAction.Enabled = idle && cbo_iconActionSelector.SelectedIndex > 0 && m_lvViewIcon.CheckedItems.Count > 0;
            bool stoppable = IsCurrentDatabase() && batchStatus == BatchStatusType.InProgress && !m_batchCancelled;
            btn_stopEntryAction.Enabled = btn_stopIconAction.Enabled = stoppable;
        }

        #endregion

        #region ListView icon actions

        private void BuildCustomIconListView()
        {
            // List View Icon
            m_lvViewIcon.Columns.Add( Resource.hdr_icon, 50 );
            m_lvViewIcon.Columns.Add( "Current size", 50, HorizontalAlignment.Center );
            m_lvViewIcon.Columns.Add( "Downloaded", 50, HorizontalAlignment.Center );
            m_lvViewIcon.Columns.Add( "Entries", 50, HorizontalAlignment.Center);
            m_lvViewIcon.Columns.Add( "Groups", 50, HorizontalAlignment.Center);
            m_lvViewIcon.Columns.Add( "Total", 50, HorizontalAlignment.Center);
            m_lvViewIcon.Columns.Add( "URLs", 50, HorizontalAlignment.Center );

            m_lvIconsColumnSorter = new ListViewLayoutManager();

            m_lvIconsColumnSorter.AddColumnComparer(0, new IntegerAsStringComparer(false));
            m_lvIconsColumnSorter.AddColumnComparer(1, new SizeComparer(false));
            m_lvIconsColumnSorter.AddColumnComparer(2, new SizeComparer(false));
            m_lvIconsColumnSorter.AddColumnComparer(3, new IntegerAsStringComparer(false));
            m_lvIconsColumnSorter.AddColumnComparer(4, new IntegerAsStringComparer(false));
            m_lvIconsColumnSorter.AddColumnComparer(5, new IntegerAsStringComparer(false));
            m_lvIconsColumnSorter.AddColumnComparer(6, new IntegerAsStringComparer(false));
            m_lvIconsColumnSorter.AddDefaultSortedColumn(0,false);

            m_lvIconsColumnSorter.AutoWidthColumn = false;
            m_lvIconsColumnSorter.CheckAllCheckBox = cb_allIconsSelection;

            ListViewLayoutManager.dlgStatisticMessageUpdater  ehStats = delegate(String msg) {
                //tsl_nbIcons.Text = msg;
            };
            m_lvIconsColumnSorter.AssignStatisticMessageUpdater(ehStats, true, false, "%3 of %1 checked");

            ListViewLayoutManager.dlgMultiCheckingCheckBoxes ehMulti = delegate(IList<ListViewItem> lst) { UpdateStartAndStopButtons(); };
            m_lvIconsColumnSorter.DefineMultiCheckingBehavior(ehMulti);
            m_lvIconsColumnSorter.EnableMultiCheckingControl();

            m_lvIconsColumnSorter.ApplyToListView( this.m_lvViewIcon );

            ehMulti(null); // Disable buttons
        }

        private void CreateCustomIconList()
        {
            int cx = CompatibilityManager.ScaleIntX(16);
            int cy = CompatibilityManager.ScaleIntX(16);
            ImageList ilCustoms =
                UIUtil.BuildImageList(m_PluginHost.Database.CustomIcons, cx, cy);

            // Own this list; the all-entry list remains borrowed from KeePass.
            ImageList previousIcons = m_lvViewIcon.SmallImageList;
            m_lvViewIcon.SmallImageList = ilCustoms;
            if (previousIcons != null) previousIcons.Dispose();

            int j = 0;
            m_iconIndexer = new Dictionary<int, PwCustomIcon>();

            m_lvViewIcon.BeginUpdate();

            foreach(PwCustomIcon pwci in m_PluginHost.Database.CustomIcons)
            {
                var lvi = new ListViewItem(j.ToString(NumberFormatInfo.InvariantInfo), j);
                Image originalImage = CompatibilityManager.GetOriginalImage(pwci);

                m_iconIndexer.Add(j, pwci);
                // Current Size
                lvi.SubItems.Add(originalImage.Width.ToString(NumberFormatInfo.InvariantInfo)
                                + " x " +
                               originalImage.Height.ToString(NumberFormatInfo.InvariantInfo));
                lvi.SubItems.Add("");
                lvi.SubItems.Add(m_iconCounter.GetNbUsageInEntries(pwci).ToString(NumberFormatInfo.InvariantInfo));
                lvi.SubItems.Add(m_iconCounter.GetNbUsageInGroups(pwci).ToString(NumberFormatInfo.InvariantInfo));
                int nTotal = m_iconCounter.GetNbUsageInEntries(pwci) + m_iconCounter.GetNbUsageInGroups(pwci);
                lvi.SubItems.Add( nTotal.ToString(NumberFormatInfo.InvariantInfo));
                lvi.SubItems.Add(m_iconCounter.GetNbUrlsInEntries(pwci).ToString(NumberFormatInfo.InvariantInfo));
                UpdateIconLviFromBestIconFinder(lvi);

                lvi.Tag = pwci.Uuid;
                m_lvViewIcon.Items.Add(lvi);
                ++j;
            }

            m_lvViewIcon.EndUpdate();
            m_lvIconsColumnSorter.UpdateStatistics();
        }
    
		void OnLvViewIconSelectedIndexChanged(object sender, EventArgs e)
		{
			UpdateIconPaneFromSelectedIcon();
			UpdateDownloadResultPanelFromSelectedIcon();
		}

        /// <summary>
        /// Update bestIconFinder and size in List View Item
        /// if icon has not already been downloaded
        /// </summary>
        /// <param name="iconLvi"></param>
        /// <returns>true if an update has occured. false else</returns>



        /// <summary>
        /// Update bestIconFinder and size in List View Item
        /// if icon has not already been downloaded
		/// This method is threadsafe
        /// </summary>
        /// <param name="iconLvi"></param>
        /// <returns>true if an update has occured. false else</returns>
        private bool UpdateBestIconFinderAndLviFromIconLvi(ListViewItem iconLvi) {
            int generation = m_batchGeneration;
            PwCustomIcon readIcon = null;
            var lstUris = new List<Uri>();
            if (!RunOnUi(delegate
            {
                if (!IsCurrentDatabase()) return;
                readIcon = m_iconIndexer[iconLvi.ImageIndex];
                lstUris.AddRange(m_iconCounter.GetListUris(readIcon));
            }) || readIcon == null) return false;

            bool iconChooserIndexerIsLocked = false;
            if (!RunOnUi(delegate { lock (lckIconChooserIndexerFromIcon)
            {    
                // Remark: locking should not be necessary as only one thread 
                //  to download icon can be launch at a given time and one icon is only available in the icon list
                iconChooserIndexerIsLocked = m_iconChooserIndexerFromIcon.ContainsKey(readIcon.Uuid);
                if (!iconChooserIndexerIsLocked)
                {
                    m_iconChooserIndexerFromIcon.Add(readIcon.Uuid, null);
                }
            } })) return false;
            if ( !iconChooserIndexerIsLocked) {
                UpdateAllEntriesLvi(iconLvi.SubItems[2], "...");

				
				// Retrieve images
				BestIconFinder bif;
				if (lstUris.Count > 0) {
					Uri uri1 = lstUris[0];
					bif = m_createIconFinder(uri1);
					FindBestIconForDashboard(bif, generation);
				}
				else {
					bif = BestIconFinder.BuildInstanceWithNoURLResult();
				}
				   
				var ich = new IconChooser(bif);
                bool accepted = false;
                RunOnUi(delegate
                {
                    if (IsActiveBatch(generation) && IsCurrentDatabase()) { m_iconChooserIndexerFromIcon[readIcon.Uuid] = ich; accepted = true; UpdateIconLviFromBestIconFinder(iconLvi); }
                    else if (generation == m_batchGeneration)
                    {
                        IconChooser pending;
                        if (m_iconChooserIndexerFromIcon.TryGetValue(readIcon.Uuid, out pending) && pending == null) m_iconChooserIndexerFromIcon.Remove(readIcon.Uuid);
                        iconLvi.SubItems[2].Text = "";
                    }
                });
                if (!accepted) { ich.Bif.Dispose(); return false; }
				return true;
			}
			return false;
		}
		
		private void UpdateIconLviFromBestIconFinder(ListViewItem lvi) {
            if (Thread.CurrentThread.ManagedThreadId != m_uiThreadId)
            {
                RunOnUi(delegate { UpdateIconLviFromBestIconFinder(lvi); });
                return;
            }
            if (!IsCurrentDatabase()) return;

			IconChooser ich = null;
			PwCustomIcon readIcon = m_iconIndexer[lvi.ImageIndex];
            bool iconChooserIndexerIsFound;
            lock (lckIconChooserIndexerFromIcon)
            {
                iconChooserIndexerIsFound = (m_iconChooserIndexerFromIcon.ContainsKey(readIcon.Uuid))
                 && (m_iconChooserIndexerFromIcon[readIcon.Uuid] != null);
            }
			if (iconChooserIndexerIsFound) {
				ich = m_iconChooserIndexerFromIcon[readIcon.Uuid];
			}
			else {
                UpdateAllEntriesLvi(lvi.SubItems[2], "");
				return;
			}
			if (ich.Bif.Result.ResultCode == FinderResult.RESULT_NO_URL) {
                UpdateAllEntriesLvi(lvi.SubItems[2], Resource.val_nourl);
			}
            else if (ich.Bif.Result.ResultCode == FinderResult.RESULT_MALFORMED_URL)
            {
                UpdateAllEntriesLvi(lvi.SubItems[2], Resource.val_malformedurl);
            }
			else if (ich.Bif.BestImage != null) {
                UpdateAllEntriesLvi(lvi.SubItems[2],
                    ich.Bif.BestImage.Width.ToString(NumberFormatInfo.InvariantInfo)
                    + " x " +
                    ich.Bif.BestImage.Height.ToString(NumberFormatInfo.InvariantInfo));
		    }
	    	else {
                UpdateAllEntriesLvi(lvi.SubItems[2], Resource.val_na);
	    	}
		}
		
		void UpdateIconPaneFromSelectedIcon()
		{
			ListView.SelectedListViewItemCollection sItems = m_lvViewIcon.SelectedItems;
			
			m_lvUsedEntries.Items.Clear();
			m_lvUsedGroups.Items.Clear();
	 
			if (sItems.Count > 0 ) {
				int iconId = sItems[0].ImageIndex;
				PwCustomIcon readIcon = m_iconIndexer[iconId];
				
				Image originalImage = CompatibilityManager.GetOriginalImage(readIcon);
				IEnumerator<PwEntry> myEntryEnumerator = m_iconCounter.GetListEntriesForPci(readIcon).GetEnumerator();
				IEnumerator<PwGroup> myGroupEnumerator = m_iconCounter.GetListGroupsForPci(readIcon).GetEnumerator();
				
				UpdateSelectedIconPane(originalImage, myEntryEnumerator, myGroupEnumerator, false, iconId);
				
			}
			else {
				UpdateSelectedIconPane(null, null, null, false, 0);
			}	
		}
		
		void UpdateDownloadResultPanelFromSelectedIcon() 
		{
            CurrentIconChooser = null;

			ListView.SelectedListViewItemCollection sItems = m_lvViewIcon.SelectedItems;
			if (sItems.Count > 0) {
				ListViewItem lvi = sItems[0];
				var pu = (PwUuid)lvi.Tag;
				
				if (m_iconChooserIndexerFromIcon.ContainsKey(pu)) {
					this.CurrentIconChooser =  m_iconChooserIndexerFromIcon[pu];
				}
				else {
					this.CurrentIconChooser = null;
				}				

			}

            UpdateAllDownloadIconPanel(CurrentIconChooser);
        }
		
		void OnModifyCustomIconClick()
		{
			PwCustomIcon firstIcon = m_iconIndexer[
				m_lvViewIcon.CheckedItems[0].ImageIndex];
			
			var ipf = new IconPickerForm();
			var lvEntriesOfMainForm = (ListView)GetControlFromForm( m_PluginHost.MainWindow, "m_lvEntries");
			ImageList il_allIcons = lvEntriesOfMainForm.SmallImageList; // Standard icons are the "PwIcon.Count"th first items
			ipf.InitEx(
				il_allIcons,
			    (uint)PwIcon.Count,
			    m_PluginHost.Database,
			    0,
				firstIcon.Uuid);

			if(ipf.ShowDialog(this) == DialogResult.OK && IsCurrentDatabase())
			{
				foreach (ListViewItem lvi in m_lvViewIcon.CheckedItems) {
					PwCustomIcon readIcon = m_iconIndexer[lvi.ImageIndex];
					UpdateCustomIconFromUuid( readIcon.Uuid, 
				                         (PwIcon)ipf.ChosenIconId,
				                         ipf.ChosenCustomIconUuid );
				
				}
				NotifyDatabaseModificationAndUpdateMainForm();
				ResetDashboard();
			}

			UIUtil.DestroyForm(ipf);
		}
		


        void UpdateBestIconAndPickIcon( ListViewItem lvi)
        {
            int generation = m_batchGeneration;
            if (Thread.CurrentThread.ManagedThreadId != m_uiThreadId)
            {
                UpdateBestIconFinderAndLviFromIconLvi(lvi);
                RunOnUi(delegate { if (IsActiveBatch(generation)) UpdateBestIconAndPickIcon(lvi); });
                return;
            }
            if (m_batchCancelled || batchStatus == BatchStatusType.Stopping || !IsCurrentDatabase()) return;
            PwCustomIcon readIcon = m_iconIndexer[lvi.ImageIndex];

            IconChooser cached;
            if (!m_iconChooserIndexerFromIcon.TryGetValue(readIcon.Uuid, out cached) || cached == null) return;
            BestIconFinder bif = cached.Bif;
            if (bif.BestImage != null)
            {
                PwCustomIcon newIcon = UpdateCustomIconFromImage(
                    readIcon, bif.BestImage, m_PluginHost.Database);
                if (newIcon == null || !IsCurrentDatabase()) return;
                if (!m_iconChooserIndexerFromIcon.ContainsKey(newIcon.Uuid))
                {
                    m_iconChooserIndexerFromIcon.Add(newIcon.Uuid, new IconChooser(bif));
                    UpdateIconLviFromBestIconFinder(lvi);
                }

                notifyModificationWhenCompletedLastThread = true;
            }
        }
		
		void OnRemoveCustomIconsClick()
		{
            if (batchStatus == BatchStatusType.Stopped)
            {
                var vUuidsToDelete = new List<PwUuid>();
                lock (lckBatchStatus)
                {
                    if (batchStatus == BatchStatusType.Stopped)
                    {
                        ListView.CheckedListViewItemCollection lvsiChecked = m_lvViewIcon.CheckedItems;

                        foreach (ListViewItem lvi in lvsiChecked)
                        {
                            PwUuid uuidIcon = m_iconIndexer[lvi.ImageIndex].Uuid;
                            vUuidsToDelete.Add(uuidIcon);
                        }

                        m_PluginHost.Database.DeleteCustomIcons(vUuidsToDelete);
                    }
                }

                if (vUuidsToDelete.Count > 0)
                {
                    NotifyDatabaseModificationAndUpdateMainForm();
                    ResetDashboard();
                }
            }
			
		}

        void OnPickCustomIconClick()
        {
            ListView.CheckedListViewItemCollection lvsiChecked = m_lvViewIcon.CheckedItems;
            if (!TryBeginBatch(m_lvViewIcon)) return;
            notifyModificationWhenCompletedLastThread = false;
            foreach (ListViewItem lvi in lvsiChecked)
            {
                QueueBatchWork(delegate(ListViewItem item) { UpdateBestIconAndPickIcon(item); }, lvi);

            }
        }

        void OnDownloadCustomIconClick()
		{
			ListView.CheckedListViewItemCollection lvsiChecked = m_lvViewIcon.CheckedItems;
            if (!TryBeginBatch(m_lvViewIcon)) return;
            foreach (ListViewItem lvi in lvsiChecked)
			{
                QueueBatchWork(delegate(ListViewItem item) { UpdateBestIconFinderAndLviFromIconLvi(item); }, lvi);

			}
			
			UpdateDownloadResultPanelFromSelectedIcon();
		
		}
		
		/// <summary>
		/// Replace all reference to icon with image.
		/// All entries and groups attached to refIcon will be attached to a custom icon that looks like img.
		/// </summary>
		/// <returns>PwCustomIcon if new icon has been created. null else.</returns>
		private PwCustomIcon UpdateCustomIconFromImage( PwCustomIcon refIcon, Image img, PwDatabase kdb) {
            if (Thread.CurrentThread.ManagedThreadId != m_uiThreadId)
            {
                PwCustomIcon applied = null;
                RunOnUi(delegate { applied = UpdateCustomIconFromImage(refIcon, img, kdb); });
                return applied;
            }
            if (!IsCurrentDatabase() || !ReferenceEquals(kdb, m_database)) return null;

			PwCustomIcon targetIcon = GetCustomIconFromImageAndUpdateKdbIfNecessary( img, kdb);
			
			if (targetIcon == null) return null;
			
			ICollection<PwEntry> listEntries = m_iconCounter.GetListEntriesForPci( refIcon );
			IEnumerator<PwEntry> myEntryEnumerator = listEntries.GetEnumerator();
			while (myEntryEnumerator.MoveNext()) {
				PwEntry readEntry = myEntryEnumerator.Current;
                if (!IsLiveEntry(readEntry)) continue;
                readEntry.CustomIconUuid = targetIcon.Uuid;
                kdb.Modified = true;
                kdb.UINeedsIconUpdate = true;
                readEntry.Touch(true);
			}
			
            // Entry callbacks can open modal dialogs and allow a lock/close in between.
            if (!IsCurrentDatabase()) return targetIcon;
			ICollection<PwGroup> listGroups = m_iconCounter.GetListGroupsForPci( refIcon );
			IEnumerator<PwGroup> myGroupEnumerator = listGroups.GetEnumerator();
			while (myGroupEnumerator.MoveNext()) {
				PwGroup readGroup = myGroupEnumerator.Current;
				readGroup.CustomIconUuid = targetIcon.Uuid;
			}
			
			if ( (listEntries.Count > 0) || (listGroups.Count > 0) ) {
				kdb.UINeedsIconUpdate = true;
				kdb.Modified = true;
			}
			
			return targetIcon;
			
		}
		
        private Object lckKdbCustomIcons = new Object();  // Lock
		/// <summary>
		/// Get Custom Icon from image
		/// </summary>
		/// <param name="img">Image to be compared</param>
		/// <param name="kdb">Keepass database where custom icons are based.
		/// This database will be updated if customIcons is missing.</param>
		/// <returns>Custom Icon in database. null if an error occurs</returns>
		private PwCustomIcon GetCustomIconFromImageAndUpdateKdbIfNecessary( Image img, PwDatabase kdb) {
			// From IconPickerForm.OnBtnCustomAdd - Keepass v2.29
		 	var ms = new MemoryStream();
			const int wMax = 128;
			const int hMax = 128;
		 	try {
   				 if((img.Width <= wMax) && (img.Height <= hMax))
					img.Save(ms, System.Drawing.Imaging.ImageFormat.Png);
				else
				{
					Image imgSc = CompatibilityManager.ResizedImage(img, wMax, hMax);
					imgSc.Save(ms, System.Drawing.Imaging.ImageFormat.Png);
					imgSc.Dispose();
				}
				
                byte[] msByteArray = ms.ToArray();
                lock (lckKdbCustomIcons)
                {

                    foreach (PwCustomIcon item in kdb.CustomIcons)
                    {
                        // re-use existing custom icon if it's already in the database
                        // (This will probably fail if database is used on 
                        // both 32 bit and 64 bit machines - not sure why...)
                        if (KeePassLib.Utility.MemUtil.ArraysEqual(msByteArray, item.ImageDataPng))
                        {
                            return item;
                        }
                    }

                    // Create a new custom icon for use with this entry
                    var pwci = new PwCustomIcon(new PwUuid(true),
                        ms.ToArray());
                    kdb.CustomIcons.Add(pwci);

                    ms.Close();
                    return pwci;
                }
		 	}
		 	catch (Exception e) {
                ShowDashboardMessage("Error while processing custom icon" + Environment.NewLine + e.Message, false);
		 		ms.Close();
				return null;
		 	}
			
		}	
		
		void OnPerformIconActionClick(object sender, EventArgs e)
		{
            if (!CanStartAction() || m_lvViewIcon.CheckedItems.Count == 0) return;
			switch (cbo_iconActionSelector.SelectedIndex) {
				case 1:
					OnModifyCustomIconClick();
					break;
				case 2:
					OnRemoveCustomIconsClick();
					break;
				case 3:
					OnDownloadCustomIconClick();
					break;
				case 4:
					OnPickCustomIconClick();
					break;
				default:
                    ShowDashboardMessage("Select an icon action first.", false);
					Debug.Assert(false);
					break;
			}
		}
		
		void OnIconActionSelectorSelectedIndexChanged(object sender, EventArgs e)
		{
			UpdateStartAndStopButtons();
		}
		
		
		#endregion
		
		#region ListView entries actions
		
        private void OfferMissingIconRepair()
        {
            var missing = new Dictionary<PwEntry, PwUuid>();
            foreach (PwEntry entry in m_databaseRoot.GetEntries(true))
            {
                PwUuid id = entry.CustomIconUuid;
                if (!id.Equals(PwUuid.Zero) && m_database.GetCustomIconIndex(id) < 0)
                    missing[entry] = id;
            }
            if (missing.Count == 0) return;

            var msg = new System.Text.StringBuilder();
            msg.AppendLine("These entries refer to custom icons missing from this database.");
            msg.AppendLine("Repair icons will reset them to the default key icon.").AppendLine();
            msg.AppendLine("Affected entries (" + missing.Count + ")");
            foreach (PwEntry entry in missing.Keys)
                msg.Append("  *  ").AppendLine(entry.Strings.ReadSafe(PwDefs.TitleField));

            if (ShowDashboardMessage(msg.ToString(), true) != DialogResult.Yes) return;
            if (ApplyEntryIcons(StillMissingIcons(missing), PwIcon.Key, PwUuid.Zero) > 0)
                NotifyDatabaseModificationAndUpdateMainForm();
        }

        // A modal prompt and each entry's Touch callback can pump messages.
        // Recheck the exact approved reference as each live entry is applied.
        private IEnumerable<PwEntry> StillMissingIcons(Dictionary<PwEntry, PwUuid> missing)
        {
            foreach (var pair in missing)
            {
                if (!IsCurrentDatabase()) yield break;
                if (pair.Key.CustomIconUuid.Equals(pair.Value) && m_database.GetCustomIconIndex(pair.Value) < 0)
                    yield return pair.Key;
            }
        }

        private void CreateAllEntriesList()
		{
			m_lvAllEntries.BeginUpdate();
			m_lvAllEntries.SmallImageList = m_PluginHost.MainWindow == null ? null : m_PluginHost.MainWindow.ClientIcons;

			int j=0;
			foreach(PwEntry pe in m_PluginHost.Database.RootGroup.GetEntries(true))
			{
				var lvi = new ListViewItem(pe.Strings.ReadSafe(PwDefs.TitleField));
                bool isCorrupted = false;
                // ImageIndex et Current Size
				if(pe.CustomIconUuid.Equals(PwUuid.Zero)) {
					lvi.ImageIndex = (int)pe.IconId;
					lvi.SubItems.Add("Standard");
				}
				else {
                    try
                    {
                        int iCustomIcon = m_PluginHost.Database.GetCustomIconIndex(pe.CustomIconUuid);
                        if (iCustomIcon < 0) continue; // Repair declined or reference changed.
                        lvi.ImageIndex = (int)PwIcon.Count + iCustomIcon;
                        Image img = CompatibilityManager.GetOriginalImage(
                            m_PluginHost.Database.CustomIcons[iCustomIcon]);
                        lvi.SubItems.Add(img.Width.ToString(NumberFormatInfo.InvariantInfo)
                                    + " x " +
                                   img.Height.ToString(NumberFormatInfo.InvariantInfo));
                    }
                    catch (Exception)
                    {
                        Debug.Assert(false, "Try build entry list with at list a correcupted entry");
                        isCorrupted = true;
                    }
                }
                if (!isCorrupted)
                {
                    lvi.SubItems.Add(""); // New Size

                    lvi.SubItems.Add(pe.ParentGroup.GetFullPath(".", false));
                    lvi.SubItems.Add(pe.Strings.ReadSafe(PwDefs.UrlField));

                    lvi.Tag = pe;
                    m_lvAllEntries.Items.Add(lvi);
                    UpdateEntryLviFromBestIconFinder(lvi);
                    j++;
                }
			}
			m_lvAllEntries.EndUpdate();
		}
		
		private void BuildEntriesListViews() {
			// List View Icon
			m_lvAllEntries.Columns.Add( Resource.hdr_idEntry, 150 );
			m_lvAllEntries.Columns.Add( "Current size", 50, HorizontalAlignment.Center );
			m_lvAllEntries.Columns.Add( "Downloaded", 50, HorizontalAlignment.Center );
			m_lvAllEntries.Columns.Add( Resource.hdr_group, 50, HorizontalAlignment.Center);
			m_lvAllEntries.Columns.Add( Resource.hdr_url, 150, HorizontalAlignment.Left);
			
			m_lvAllEntriesColumnSorter = new ListViewLayoutManager();
			
			m_lvAllEntriesColumnSorter.AddColumnComparer(0, new LomsonLib.UI.StringComparer(false, true));
			m_lvAllEntriesColumnSorter.AddColumnComparer(1, new SizeComparer(false));
			m_lvAllEntriesColumnSorter.AddColumnComparer(2, new SizeComparer(false));
			m_lvAllEntriesColumnSorter.AddColumnComparer(3, new LomsonLib.UI.StringComparer(false, true));
			m_lvAllEntriesColumnSorter.AddColumnComparer(4, new LomsonLib.UI.StringComparer(false, true));

			m_lvAllEntriesColumnSorter.AddDefaultSortedColumn(0,false);

			m_lvAllEntriesColumnSorter.AutoWidthColumn = false;
			m_lvAllEntriesColumnSorter.CheckAllCheckBox = cb_allEntriesSelection;
			
            ListViewLayoutManager.dlgMultiCheckingCheckBoxes ehMulti = delegate(IList<ListViewItem> lst) { UpdateStartAndStopButtons(); };
			m_lvAllEntriesColumnSorter.DefineMultiCheckingBehavior(ehMulti);
			m_lvAllEntriesColumnSorter.EnableMultiCheckingControl();
			
			m_lvAllEntriesColumnSorter.ApplyToListView( this.m_lvAllEntries );
			
			ehMulti(null); // Disable buttons
			
		}
		
		void OnLvAllEntriesSelectedIndexChanged(object sender, EventArgs e)
		{
			ListView.SelectedListViewItemCollection sItems = m_lvAllEntries.SelectedItems;
			
			if (sItems.Count > 0) {
				var pe = (PwEntry)sItems[0].Tag;
				this.CurrentIconChooser = 
					m_iconChooserIndexerFromEntry.ContainsKey(pe) ? 
					m_iconChooserIndexerFromEntry[pe] : null;
			}
			if ((sItems.Count > 0 ) &&
			    (sItems[0].ImageIndex >= ((int)PwIcon.Count)) ) {
				PwCustomIcon readIcon;
				int indexIcon = sItems[0].ImageIndex - (int)PwIcon.Count;
				readIcon = m_iconIndexer[indexIcon];
				
				Image originalImage = CompatibilityManager.GetOriginalImage(readIcon);
				IEnumerator<PwEntry> myEntryEnumerator = m_iconCounter.GetListEntriesForPci( readIcon ).GetEnumerator();
				IEnumerator<PwGroup> myGroupEnumerator = m_iconCounter.GetListGroupsForPci( readIcon ).GetEnumerator();
				
				UpdateSelectedIconPane( originalImage, myEntryEnumerator,  myGroupEnumerator, false, indexIcon);
			}
			else if ((sItems.Count > 0 ) &&
			    (sItems[0].ImageIndex <
			          ((int)PwIcon.Count)) ){
				int iIcon = sItems[0].ImageIndex;
				Image originalImage = m_stdIcons[iIcon];
				IEnumerator<PwEntry> myEntryEnumerator =
					m_iconCounter.GetListEntriesForStandardIcon(
						(PwIcon)sItems[0].ImageIndex ).GetEnumerator();
				IEnumerator<PwGroup> myGroupEnumerator =
					m_iconCounter.GetListGroupsForStandardIcon(
						(PwIcon)sItems[0].ImageIndex  ).GetEnumerator();
				
				UpdateSelectedIconPane( originalImage, myEntryEnumerator,  myGroupEnumerator, true, iIcon);
			}
			
			else {
				UpdateSelectedIconPane(null, null, null, false, 0);
			}	
			UpdateDownloadResultPaneFromSelectedEntry();
		
		}
		
		void UpdateDownloadResultPaneFromSelectedEntry() 
		{
            CurrentIconChooser = null;

			ListView.SelectedListViewItemCollection sItems = m_lvAllEntries.SelectedItems;
			if (sItems.Count > 0) {
				ListViewItem lvi = sItems[0];
				
				var pe = (PwEntry)lvi.Tag;
				
				if (m_iconChooserIndexerFromEntry.ContainsKey(pe)) {
					this.CurrentIconChooser = m_iconChooserIndexerFromEntry[pe];
				}
				
			}


            UpdateAllDownloadIconPanel(CurrentIconChooser);
        }
				
        void OnDownloadCustomIconClickForEntries()
		{
			ListView.CheckedListViewItemCollection lvsiChecked = m_lvAllEntries.CheckedItems;
            if (!TryBeginBatch(m_lvAllEntries)) return;
			foreach(ListViewItem lvi in lvsiChecked)
			{
				QueueBatchWork(delegate(ListViewItem item) { UpdateBestIconFinderAndLviFromEntryLvi(item); }, lvi);
			}
			
			OnLvAllEntriesSelectedIndexChanged(null,null);
		
		}
        
        void UpdateBestIconAndPickIconForEntries(ListViewItem lvi)
		{
            int generation = m_batchGeneration;
            if (Thread.CurrentThread.ManagedThreadId != m_uiThreadId)
            {
                UpdateBestIconFinderAndLviFromEntryLvi(lvi);
                RunOnUi(delegate { if (IsActiveBatch(generation)) UpdateBestIconAndPickIconForEntries(lvi); });
                return;
            }
            if (m_batchCancelled || batchStatus == BatchStatusType.Stopping || !IsCurrentDatabase()) return;

			var readEntry = (PwEntry)lvi.Tag;
				
            IconChooser ich;
            if (!m_iconChooserIndexerFromEntry.TryGetValue(readEntry, out ich)) return;
			if ((ich != null) && (ich.ChoosenIcon != null)) {
				PwCustomIcon newIcon = UpdateEntryFromImage(
					readEntry, ich.ChoosenIcon, m_PluginHost.Database);
                if (newIcon == null || !IsCurrentDatabase()) return;
                UpdateEntryLviFromBestIconFinder(lvi);
                notifyModificationWhenCompletedLastThread = true;
            }
			
		}



        void OnPickCustomIconClickForEntries()
        {
            ListView.CheckedListViewItemCollection lvsiChecked = m_lvAllEntries.CheckedItems;
            if (!TryBeginBatch(m_lvAllEntries)) return;
            notifyModificationWhenCompletedLastThread = false;
            foreach (ListViewItem lvi in lvsiChecked)
            {
                QueueBatchWork(delegate(ListViewItem item) { UpdateBestIconAndPickIconForEntries(item); }, lvi);

            }
        }
		
        void OnModifyIconClickForEntries()
		{
            if (batchStatus == BatchStatusType.Stopped)
            {
                bool resetDashboardAndNotifyNeeded = false;
                lock (lckBatchStatus)
                {
                    if (batchStatus == BatchStatusType.Stopped)
                    {
                        if (m_lvAllEntries.CheckedItems.Count == 0) return;
                        ListViewItem firstlvi = m_lvAllEntries.CheckedItems[0];
                        var pe = (PwEntry)firstlvi.Tag;
                        var ipf = new IconPickerForm();
                        var lvEntriesOfMainForm = (ListView)GetControlFromForm(m_PluginHost.MainWindow, "m_lvEntries");
                        ImageList il_allIcons = lvEntriesOfMainForm.SmallImageList; // Standard icons are the "PwIcon.Count"th first items
                        ipf.InitEx(
                            il_allIcons,
                            (uint)PwIcon.Count,
                            m_PluginHost.Database,
                            (uint)pe.IconId,
                            pe.CustomIconUuid);

                        if (ipf.ShowDialog(this) == DialogResult.OK && IsCurrentDatabase())
                        { // New icon has been choosen
                            var selected = new List<PwEntry>();
                            foreach (ListViewItem row in m_lvAllEntries.CheckedItems) selected.Add((PwEntry)row.Tag);
                            ApplyEntryIcons(selected, (PwIcon)ipf.ChosenIconId, ipf.ChosenCustomIconUuid);
                            resetDashboardAndNotifyNeeded = true;
                        }
                        UIUtil.DestroyForm(ipf);
                    }

                }

                if (resetDashboardAndNotifyNeeded)
                {
                    ResetDashboard();
                    NotifyDatabaseModificationAndUpdateMainForm();
                }
            }
        	
		}
		
        void OnPerformEntryActionClick(object sender, EventArgs e)
		{
            if (!CanStartAction() || m_lvAllEntries.CheckedItems.Count == 0) return;
			switch (cbo_entryActionSelector.SelectedIndex) {
				case 1:
					OnModifyIconClickForEntries();
					break;
				case 2:
					OnDownloadCustomIconClickForEntries();
					break;
				case 3:
					OnPickCustomIconClickForEntries();
					break;
				default:
                    ShowDashboardMessage("Select an entry action first.", false);
					Debug.Assert(false);
					break;
			}
		}
        
        private delegate void UpdateAllEntriesLviCallBack(ListViewItem.ListViewSubItem lvsi, string newValue);
        
        private void UpdateAllEntriesLvi(ListViewItem.ListViewSubItem lvsi, string newValue)
        {
            RunOnUi(delegate { lvsi.Text = newValue; });
        }
        
		/// <summary>
		/// Update bestIconFinder and size in List View Item
		/// if icon has not already been downloaded.
		/// This method is threadsafe
		/// </summary>
		/// <param name="iconLvi">ListViewItem representing entry</param>
		/// <returns>true if an update has occured. false else</returns>
		private bool UpdateBestIconFinderAndLviFromEntryLvi(ListViewItem iconLvi) {
            int generation = m_batchGeneration;
            PwEntry pe = null;
            string readUrl = null;
            if (!RunOnUi(delegate
            {
                var candidate = (PwEntry)iconLvi.Tag;
                if (IsLiveEntry(candidate))
                {
                    pe = candidate;
                    readUrl = candidate.Strings.ReadSafe(PwDefs.UrlField);
                }
            }) || pe == null) return false;
			
			bool iconChooserIndexerIsLocked = false;
            if (!RunOnUi(delegate { lock (lckIconChooserIndexerFromEntry) {
                iconChooserIndexerIsLocked = m_iconChooserIndexerFromEntry.ContainsKey(pe);
                if (!iconChooserIndexerIsLocked) m_iconChooserIndexerFromEntry.Add(pe, null);
            } })) return false;
			if ( !iconChooserIndexerIsLocked ) {
				UpdateAllEntriesLvi( iconLvi.SubItems[2], "...");
			
				BestIconFinder bif;
				if (!string.IsNullOrEmpty(readUrl)) {
					String urlFieldValue = LomsonLib.Utility.URLUtility.addUrlHttpPrefix(readUrl);

                    try
                    {   // Detect non-managed URL Format
                        var siteUri = new Uri(urlFieldValue);
                        bif = m_createIconFinder(siteUri);
                        FindBestIconForDashboard(bif, generation);
                    }
                    catch (Exception)
                    {
                        bif = BestIconFinder.BuildInstanceWithMalformedURLResult();                        
                    }
				}
				else {
                    bif = BestIconFinder.BuildInstanceWithNoURLResult();
				}
				   
				var ich = new IconChooser(bif);
                bool accepted = false;
                RunOnUi(delegate
                {
                    if (IsActiveBatch(generation) && IsLiveEntry(pe) && pe.Strings.ReadSafe(PwDefs.UrlField) == readUrl) { m_iconChooserIndexerFromEntry[pe] = ich; accepted = true; UpdateEntryLviFromBestIconFinder(iconLvi); }
                    else if (generation == m_batchGeneration)
                    {
                        IconChooser pending;
                        if (m_iconChooserIndexerFromEntry.TryGetValue(pe, out pending) && pending == null) m_iconChooserIndexerFromEntry.Remove(pe);
                        iconLvi.SubItems[2].Text = "";
                    }
                });
                if (!accepted) { ich.Bif.Dispose(); return false; }
			    return true;
			}
			return false;
		}    

		// This method is threadsafe
        private void UpdateEntryLviFromBestIconFinder( ListViewItem lvi) {
            if (Thread.CurrentThread.ManagedThreadId != m_uiThreadId)
            {
                RunOnUi(delegate { UpdateEntryLviFromBestIconFinder(lvi); });
                return;
            }
            if (!IsCurrentDatabase()) return;

			IconChooser ich = null;
        	var pe = (PwEntry)lvi.Tag;
        	lock (lckIconChooserIndexerFromEntry) {
				if (m_iconChooserIndexerFromEntry.ContainsKey(pe)) {
					ich = m_iconChooserIndexerFromEntry[pe];
				}
				else {
        			UpdateAllEntriesLvi(lvi.SubItems[2],"");
					return;
				}
        	}
            if (ich == null) { UpdateAllEntriesLvi(lvi.SubItems[2], ""); return; }
			if (ich.Bif.Result.ResultCode == FinderResult.RESULT_NO_URL) {
        		UpdateAllEntriesLvi(lvi.SubItems[2],Resource.val_nourl);
			}
            else if (ich.Bif.Result.ResultCode == FinderResult.RESULT_MALFORMED_URL)
            {
                UpdateAllEntriesLvi(lvi.SubItems[2], Resource.val_malformedurl);
            }
            else if (ich.Bif.BestImage != null) {
		    	UpdateAllEntriesLvi(
        			lvi.SubItems[2],
        			ich.Bif.BestImage.Width.ToString(NumberFormatInfo.InvariantInfo)
	                + " x " +
	                ich.Bif.BestImage.Height.ToString(NumberFormatInfo.InvariantInfo)
	               );
		    }
	    	else {
		    	UpdateAllEntriesLvi(
        			lvi.SubItems[2],
        			Resource.val_na
        		);
	    	}
		}
		
		void OnEntryActionSelectorSelectedIndexChanged(object sender, EventArgs e)
		{
            UpdateStartAndStopButtons();
		}
		
		/// <summary>
		/// Replace custom icon of entry with image.
		/// </summary>
		/// <returns>PwCustomIcon if new icon has been created. null else.</returns>
		private PwCustomIcon UpdateEntryFromImage( PwEntry pe, Image img, PwDatabase kdb) {
            if (Thread.CurrentThread.ManagedThreadId != m_uiThreadId)
            {
                PwCustomIcon applied = null;
                RunOnUi(delegate { applied = UpdateEntryFromImage(pe, img, kdb); });
                return applied;
            }
            if (!IsCurrentDatabase() || !ReferenceEquals(kdb, m_database) || !IsLiveEntry(pe)) return null;

			PwCustomIcon targetIcon = GetCustomIconFromImageAndUpdateKdbIfNecessary( img, kdb);
			
			if (targetIcon == null) return null;
			if (targetIcon.Uuid == pe.CustomIconUuid) return targetIcon;
            pe.CustomIconUuid = targetIcon.Uuid;
            kdb.Modified = true;
            kdb.UINeedsIconUpdate = true;
            pe.Touch(true);
			
			return targetIcon;
		}
		
		#endregion
		
		#region Common methods
		private void NotifyDatabaseModificationAndUpdateMainForm() {
            if (!IsCurrentDatabase()) return;
			m_PluginHost.Database.Modified = true;
            m_PluginHost.Database.UINeedsIconUpdate = true;
            m_PluginHost.MainWindow.UpdateUI(true, null, false, null, true, null, true);
		}
		
		void OnDetailsCheckedChanged(object sender, EventArgs e)
		{
			m_lvDownloadResult.View = rbu_details.Checked ? 
				View.Details : View.LargeIcon;
		}
		
		void OnDownloadResultSelectedIndexChanged(object sender, EventArgs e)
		{
			if (this.CurrentIconChooser == null) 
				return;
			
			this.CurrentIconChooser.ChoosenIndex = 
				m_lvDownloadResult.SelectedItems.Count > 0 ? 
				(Int32)m_lvDownloadResult.SelectedItems[0].Tag : 0;
			
			UpdateImagesInDownloadPanel( this.CurrentIconChooser );
		}
		
		private void UpdateCustomIconFromUuid(
			PwUuid srcCustomUuid,
			PwIcon dstStandardIcon,
			PwUuid dstCustomUuid ) {
			
				ICollection<PwEntry> myEntriesCollection =
						m_iconCounter.GetListEntriesForUuid( srcCustomUuid );
				
				ICollection<PwGroup> myGroupsCollection =
						m_iconCounter.GetListGroupsFromUuid( srcCustomUuid );
				
				if(!dstCustomUuid.Equals(PwUuid.Zero)) // Custom icon
				{
					foreach (PwEntry pe in myEntriesCollection) {
						pe.CustomIconUuid = dstCustomUuid;
					}
					foreach (PwGroup pg in myGroupsCollection) {
						pg.CustomIconUuid = dstCustomUuid;
					}				
				}
				else // Standard icon
				{
					foreach (PwEntry pe in myEntriesCollection) {
						pe.IconId = dstStandardIcon;
						pe.CustomIconUuid = PwUuid.Zero;
					}
					foreach (PwGroup pg in myGroupsCollection) {
						pg.IconId = dstStandardIcon;
						pg.CustomIconUuid = PwUuid.Zero;
					}

				}
		}
		
		private void UpdateSelectedIconPane( 
		    Image srcImg,
		    IEnumerator<PwEntry> peEnum,
		    IEnumerator<PwGroup> pgEnum,
		    bool isStandardIcon,
		    int iIcon) {
			
			if (srcImg != null) {
				SetPreview(pbo_selectedIcon128, srcImg, 128);
				SetPreview(pbo_selectedIcon64, srcImg, 64);
				SetPreview(pbo_selectedIcon32, srcImg, 32);
				SetPreview(pbo_selectedIcon16, srcImg, 16);
				if (!isStandardIcon) {
					lbl_originalSize.Text =
						"Custom Icon " + iIcon + " : " +
						srcImg.Width +
						" x " +
						srcImg.Height;
				}
				else {
					lbl_originalSize.Text = "Standard Icon " + iIcon + "";
				}
			}
			else {
				lbl_originalSize.Text = "";
				SetPreview(pbo_selectedIcon128, null, 1);
				SetPreview(pbo_selectedIcon64, null, 1);
				SetPreview(pbo_selectedIcon32, null, 1);
				SetPreview(pbo_selectedIcon16, null, 1);
			}
			
			m_lvUsedEntries.BeginUpdate();
			m_lvUsedGroups.BeginUpdate();
			
			m_lvUsedEntries.Items.Clear();
			m_lvUsedGroups.Items.Clear();
	 
			if (peEnum != null) {
				// Update entry and group list
				// It is necessary to add all subitems to listView in a single oneshot.
				// On the other case, a runtime exception occurs when the listView is sorted
				// and the sort condition take into account one of the nth column, n > 1
				while (peEnum.MoveNext()) {
					PwEntry readEntry = peEnum.Current;
					
					var lvi = new ListViewItem( readEntry.Strings.ReadSafe( PwDefs.TitleField ) );
					lvi.SubItems.Add( readEntry.Strings.ReadSafe( PwDefs.UserNameField ) );
					lvi.SubItems.Add( readEntry.Strings.ReadSafe( PwDefs.UrlField ) );
					lvi.SubItems.Add( readEntry.ParentGroup.GetFullPath(".", false) );
					m_lvUsedEntries.Items.Add(lvi);
				}
			}
			if (pgEnum != null) {
				while (pgEnum.MoveNext()) {
					PwGroup readGroup = pgEnum.Current;
					var lvi = new ListViewItem( readGroup.Name );
					lvi.SubItems.Add( readGroup.GetFullPath() );
					m_lvUsedGroups.Items.Add( lvi );
				}
			}
			
			m_lvUsedEntries.EndUpdate();
			m_lvUsedGroups.EndUpdate();
            FitColumns(m_lvUsedEntries, m_lvUsedGroups);
		}
		
		/// <summary>
		/// Update all sizes of choosen image in download panel
		/// </summary>
		/// <param name="ich"></param>
		private void UpdateImagesInDownloadPanel(IconChooser ich) {
			Image img = null;
			if (ich != null)
				img = ich.ChoosenIcon;
			
			if (img != null) {
				SetPreview(pbo_downloadedIcon128, img, 128);
				SetPreview(pbo_downloadedIcon64, img, 64);
				SetPreview(pbo_downloadedIcon32, img, 32);
				SetPreview(pbo_downloadedIcon16, img, 16);
				lbl_newSize.Text =
					"New Size : " +
					img.Width +
					" x " +
					img.Height;
			}
			else {
				SetPreview(pbo_downloadedIcon128, null, 1);
				SetPreview(pbo_downloadedIcon64, null, 1);
				SetPreview(pbo_downloadedIcon32, null, 1);
				SetPreview(pbo_downloadedIcon16, null, 1);
				m_lvDownloadResult.Items.Clear();
				lbl_newSize.Text = "New Size :";
			}
		}
		
        private void UpdateAllDownloadIconPanel(IconChooser chooser)
        {
            m_lvDownloadResult.BeginUpdate();
            try
            {
                m_lvDownloadResult.Items.Clear();
                ClearDownloadImages();
                rtb_details.Clear();
                if (chooser != null)
                {
                    m_lvDownloadResult.LargeImageList = new ImageList { ImageSize = new Size(64, 64), ColorDepth = ColorDepth.Depth32Bit };
                    m_lvDownloadResult.SmallImageList = new ImageList { ImageSize = new Size(32, 32), ColorDepth = ColorDepth.Depth32Bit };
                    int index = 0;
                    foreach (ImageInfo info in chooser.Bif.ListImageInfo)
                    {
                        var row = new ListViewItem((index + 1).ToString(NumberFormatInfo.InvariantInfo));
                        row.SubItems.Add(info.ImgData.Width + " \u00D7 " + info.ImgData.Height);
                        row.SubItems.Add(info.Url);
                        row.ImageIndex = index;
                        row.Tag = index;
                        row.Selected = chooser.ChoosenIndex == index;
                        using (Image large = OwnedPreview(info.ImgData, 64)) m_lvDownloadResult.LargeImageList.Images.Add(large);
                        using (Image small = OwnedPreview(info.ImgData, 32)) m_lvDownloadResult.SmallImageList.Images.Add(small);
                        m_lvDownloadResult.Items.Add(row);
                        index++;
                    }
                    rtb_details.Text = chooser.Bif.Details;
                }
            }
            finally { m_lvDownloadResult.EndUpdate(); }
            UpdateImagesInDownloadPanel(chooser);
            FitColumns(m_lvDownloadResult);
        }

		public static Control GetControlFromForm(Control form, String name) {
			Control[] cntrls = form.Controls.Find(name, true);
			return cntrls.Length == 0 ? null : cntrls[0];
	    }

        #endregion

    }
    
    /// <summary>
    /// Class to compare size stored as width x height
    /// compare only Width
    /// </summary>
    public class SizeComparer:BaseSwappableStringComparer
	{
		private enum OperandType { str, num, size };
		
		
		public SizeComparer( bool defaultSwapped )
			:base( defaultSwapped) {
			
		}
		
		public override int Compare( String obj1, String obj2) {
			
			string cmpStr1 = GetString1( obj1, obj2);
			string cmpStr2 = GetString2( obj1, obj2);
			
			var op1 = new Operand( cmpStr1);
			var op2 = new Operand( cmpStr2);
			
			if ( (op1.Ot == OperandType.size)
			    && (op2.Ot == OperandType.size) ) {
				int sum1 = op1.LeftInt + op1.RightInt;
				int sum2 = op2.LeftInt + op2.RightInt;
				return sum1.CompareTo(sum2);
			}
			
			if (op1.Ot == OperandType.size) { return 1;  }
			if (op2.Ot == OperandType.size) { return -1; }
			
			if ( (op1.Ot == OperandType.num)
			    && (op2.Ot == OperandType.num) ) {
				return op1.LeftInt.CompareTo(op2.LeftInt);
			}
			
			if (op1.Ot == OperandType.num) { return 1;  }
			if (op2.Ot == OperandType.num) { return -1; }
			
			// op1.Ot == OperandType.str
			// op2.Ot == OperandType.str
			return string.Compare(op1.InitialString, op2.InitialString, StringComparison.CurrentCulture);
		}
		
		public int Compare2( String obj1, String obj2) {
			
			string cmpStr1 = GetString1( obj1, obj2);
			string cmpStr2 = GetString2( obj1, obj2);
			
			string[] cmpStrInts1 = cmpStr1.Split('x');
			string[] cmpStrInts2 = cmpStr2.Split('x');
			
			string cmpStrInt1_1 = cmpStrInts1[0].Trim();
			string cmpStrInt2_1 = cmpStrInts2[0].Trim();
			
			// One string is empty or starts with x
			if (string.IsNullOrEmpty(cmpStrInt2_1)) {
				return 1;
			} else if (string.IsNullOrEmpty(cmpStrInt1_1)) {
				return -1;
			}
			
			// One string does not have right operator
			if (cmpStrInts2.Length <= 1) { return 1; }
			string cmpStrInt2_2 = cmpStrInts2[1].Trim();
			if (cmpStrInts1.Length <= 1) { return -1; }
			string cmpStrInt1_2 = cmpStrInts1[1].Trim();
			
			
			// Parse left operator. If not parsable, not parsable string is the first
			bool parseOK;
			int iComp2_1;	parseOK = int.TryParse(cmpStrInt2_1, out iComp2_1);
			if (!parseOK) {	return 1; }
			int iComp1_1;   parseOK = int.TryParse(cmpStrInt1_1, out iComp1_1);
			if (!parseOK) {	return -1; }
			
			// Parse right operator.
			int iComp2_2;	parseOK = int.TryParse(cmpStrInt2_2, out iComp2_2);
			if (!parseOK) {	return 1; }
			int iComp1_2;   parseOK = int.TryParse(cmpStrInt1_2, out iComp1_2);
			if (!parseOK) {	return -1; }
			int sum1 = iComp1_1 + iComp1_2;
			int sum2 = iComp2_1 + iComp2_2;
			if ( sum1 > sum2 ) { return 1; }
			if ( sum1 < sum2 ) { return -1; }
			
			return 0; // sums are equals
		}
		
		public static string basicTest() {
			var sc = new SizeComparer(false);
			string result = "";
			string nl = System.Environment.NewLine;
			result += "  str1        str2         expected   effective" + nl;
			result += nl;
			result += " Nominal tests" + nl;
			result += " 10 x 10       10 x 10         0        " + sc.Compare("10 x 10", "10 x 10") + nl;
			result += " 20 x 20       10 x 10         1        " + sc.Compare("20 x 20", "10 x 10") + nl;
			result += " 10 x 10       20 x 20        -1        " + sc.Compare("10 x 10", "10  x 20") + nl;
			result += " 10 x 10       100 x 100      -1        " + sc.Compare("10 x 10", "100 x 100") + nl;
			result += nl;
			result += " Asymmetry" + nl;
			result += " 109 x 10      101 x 9         0        " + sc.Compare("109 x 01", "101 x 9") + nl;
			result += " 10 x 10       10 x 11        -1        " + sc.Compare("10 x 10", "10 x 11") + nl;
			result += nl;
			result += " Only Numbers" + nl;
			result += " 10            20             -1        " + sc.Compare("10", "20") + nl;
			result += " 20            10              1        " + sc.Compare("20", "10") + nl;
			result += " 01            100            -1        " + sc.Compare("01", "100") + nl;
			result += " 100           01              1        " + sc.Compare("100", "01") + nl;
			result += nl;
			result += " Exceptional" + nl;
			result += " 10 x 10       10   x 10       0        " + sc.Compare("10 x 10", "10   x 10") + nl;
			result += " 10 x 10       10              1        " + sc.Compare("10 x 10", "10") + nl;
			result += " 10            10 x 10        -1        " + sc.Compare("10", "10 x 10") + nl;
			result += nl;
			result += " Compare with string" + nl;
			result += " abcd          10 x 10        -1        " + sc.Compare("abcd", "10 x 10")  + nl;
			result += " 10 x 10       abcd            1        " + sc.Compare("10 x 10", "abcd") + nl;
			result += " abcd          defg           -1        " + sc.Compare("abcd", "defg") + nl;
			result += " defg          abcd            1        " + sc.Compare("defg", "abcd") + nl;
			result += " abxcd         defg           -1        " + sc.Compare("abxcd", "defg") + nl;
			result += " defg          abxcd           1        " + sc.Compare("defg", "abxcd") + nl;
			result += " dexfg         abxcd           1        " + sc.Compare("dexfg", "abxcd") + nl;
			return result;
		}
		
		private class Operand {
			
			// Properties
			public String InitialString {get; private set;}
			public OperandType Ot {get; private set; }
			public int LeftInt {get; private set;}
			public int RightInt {get; private set;}
			
			
			public Operand(string str) {
				InitialString = str.Trim();
				computeType();
			}
			
			private void computeType() {
				
				if (string.IsNullOrEmpty( this.InitialString )) {
					Ot = OperandType.str;
					return;
				}
				
				string[] strs = this.InitialString.Split('x');
				
				if (strs.Length > 2) {
					Ot = OperandType.str;
					return;
				}
				
				if (strs.Length == 1) {
					int intResult;
					bool parseOK = int.TryParse( strs[0], out intResult );
					if (parseOK) {
						Ot = OperandType.num;
						this.LeftInt = intResult;
						return;
					}
					else {
						Ot = OperandType.str;
						return;
					}
				}
				
				if (strs.Length == 2) {
					int intResult1;
					bool parseOK1 = int.TryParse( strs[0], out intResult1 );
					int intResult2;
					bool parseOK2 = int.TryParse( strs[1], out intResult2 );
					if (parseOK1 && parseOK2) {
						this.LeftInt  = intResult1;
						this.RightInt = intResult2;
						Ot = OperandType.size;
					}
					else {
						Ot = OperandType.str;
					}
				}
			}
		}
			
		
	}
}

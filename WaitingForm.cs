using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Data;
using System.Drawing;
using System.Linq;
using System.Text;
using System.Windows.Forms;

namespace CustomIconDashboarderPlugin
{
    public partial class WaitingForm : Form, KeePass.UI.IGwmWindow
    {
        private bool registered;

        public WaitingForm()
        {
            InitializeComponent();
            lbl_waitingMessage.BackColor = Color.Transparent;
            Load += delegate
            {
                if (registered) return;
                registered = true;
                KeePass.UI.GlobalWindowManager.AddWindow(this, this);
            };
            FormClosed += delegate { Unregister(); };
            Disposed += delegate { Unregister(); };
        }

        private void Unregister()
        {
            if (!registered) return;
            registered = false;
            KeePass.UI.GlobalWindowManager.RemoveWindow(this);
        }

        public bool CanCloseWithoutDataLoss { get { return true; } }

        public void SetMessage(string msg)
        {
            lbl_waitingMessage.Text = msg;
        }

    }
}

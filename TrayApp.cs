using System;
using System.Drawing;
using System.Threading;
using System.Windows.Forms;
using Microsoft.Win32;

namespace InputRouter
{
    sealed class TrayApp : ApplicationContext
    {
        readonly Config _cfg;
        readonly Link _link;
        readonly Router _router;
        readonly WinClipboard _clipboard;
        readonly ClipPeer _clip;
        readonly ClipLink _clipLink;
        readonly NotifyIcon _icon;
        readonly Icon _blue, _red;
        readonly SynchronizationContext _ui;
        readonly ToolStripMenuItem _status, _clipStatus, _cancel, _toggle, _auto;
        string _transfer;
        OptionsForm _options;

        public TrayApp()
        {
            SynchronizationContext.SetSynchronizationContext(new WindowsFormsSynchronizationContext());
            _ui = SynchronizationContext.Current;
            _cfg = Config.LoadUser();
            _blue = Icons.Tray(Icons.Blue);
            _red = Icons.Tray(Icons.Red);

            _status = new ToolStripMenuItem { Enabled = false };
            _clipStatus = new ToolStripMenuItem { Enabled = false };
            _cancel = new ToolStripMenuItem("Anuluj przesyłanie plików", null, (s, e) => _clip.CancelTransfer()) { Visible = false };
            _toggle = new ToolStripMenuItem("", null, (s, e) => _router.Toggle()) { ShortcutKeyDisplayString = "Scroll Lock" };
            _auto = new ToolStripMenuItem("Uruchamiaj z systemem", null, (s, e) => SetAutostart(!_cfg.Autostart));
            var menu = new ContextMenuStrip();
            menu.Items.AddRange(new ToolStripItem[]
            {
                _status, _clipStatus, _cancel, new ToolStripSeparator(), _toggle,
                new ToolStripMenuItem("Opcje…", null, (s, e) => ShowOptions()), _auto,
                new ToolStripSeparator(), new ToolStripMenuItem("Zakończ", null, (s, e) => Quit())
            });
            _icon = new NotifyIcon { Icon = _blue, ContextMenuStrip = menu };

            _link = new Link(_cfg);
            _router = new Router(_link);
            _clipboard = new WinClipboard();
            _clip = new ClipPeer(_clipboard, agent: false);
            _clip.Notice += s => _ui.Post(_ => _icon.ShowBalloonTip(4000, "Wspólny schowek", s, ToolTipIcon.Info), null);
            _clip.Progress += s => _ui.Post(_ => { if (_transfer != s) { _transfer = s; UpdateUi(); } }, null);
            FocusClipboard();
            _router.ModeChanged += FocusClipboard;
            _clipLink = new ClipLink(_link, _cfg, _clip);
            _link.Changed += () => _ui.Post(_ => UpdateUi(), null);
            _router.ModeChanged += () => _ui.Post(_ => UpdateUi(), null);
            _router.SwitchRefused += () => _ui.Post(_ => _icon.ShowBalloonTip(3000, "Nie można przełączyć", _link.Status, ToolTipIcon.Warning), null);
            _icon.MouseClick += (s, e) => { if (e.Button == MouseButtons.Left) _router.Toggle(); };
            SystemEvents.SessionSwitch += OnSession;
            UpdateUi();
            _icon.Visible = true;

            if (_cfg.Autostart && Setup.IsAdmin)
                try { Setup.SetAutostart(true); }
                catch (Exception e) { _icon.ShowBalloonTip(5000, "Autostart nie został ustawiony", e.Message, ToolTipIcon.Warning); }
            if (_cfg.Host == "") ShowOptions();
        }

        void FocusClipboard() => _clip.Focus(_router.Remote, (long)_cfg.ClipboardMaxGb << 30);

        void OnSession(object s, SessionSwitchEventArgs e)
        {
            if (e.Reason == SessionSwitchReason.SessionLock) _router.SetRemote(false);
            if (e.Reason == SessionSwitchReason.SessionUnlock) _router.ForgetHeldKeys();
        }

        void UpdateUi()
        {
            bool r = _router.Remote;
            _icon.Icon = r ? _red : _blue;
            string text = (r ? "Sterujesz: DRUGI komputer" : "Sterujesz: TEN komputer") + "\n" + (_transfer ?? _link.Status);
            _icon.Text = text.Length > 63 ? text.Substring(0, 63) : text;
            _status.Text = _link.Status;
            _clipStatus.Text = _transfer ?? (_link.PeerHasClipboard ? "Wspólny schowek działa" : "Schowek: zainstaluj ponownie na drugim komputerze");
            _clipStatus.Visible = _cfg.Clipboard && _link.Connected;
            _cancel.Visible = _transfer != null;
            _toggle.Text = r ? "Steruj tym komputerem" : "Steruj drugim komputerem";
            _auto.Checked = _cfg.Autostart;
            _options?.SetStatus(_link.Connected, _link.Status);
        }

        bool SetAutostart(bool on)
        {
            try
            {
                if (!Setup.IsAdmin) throw new Exception("Uruchom program jako administrator, żeby zmienić autostart.");
                Setup.SetAutostart(on);
                _cfg.Autostart = on;
                _cfg.Save(Config.UserPath);
            }
            catch (Exception e) { MessageBox.Show(e.Message, "InputRouter", MessageBoxButtons.OK, MessageBoxIcon.Warning); }
            UpdateUi();
            return _cfg.Autostart == on;
        }

        void ShowOptions()
        {
            if (_options == null)
            {
                _options = new OptionsForm(_cfg, SetAutostart, () => { _link.Reconfigure(_cfg); FocusClipboard(); _clipLink.Reconfigure(); });
                _options.FormClosed += (s, e) => _options = null;
                _options.Show();
                UpdateUi();
            }
            _options.Activate();
        }

        void Quit()
        {
            SystemEvents.SessionSwitch -= OnSession;
            _router.Dispose();
            _clipLink.Dispose();
            _clipboard.Dispose();
            _link.Dispose();
            _icon.Visible = false;
            ExitThread();
        }

    }
}

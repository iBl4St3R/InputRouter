using System;
using System.Drawing;
using System.Windows.Forms;

namespace InputRouter
{
    sealed class OptionsForm : Form
    {
        readonly Label _status = new Label { AutoSize = true, Margin = new Padding(3, 6, 3, 10) };

        public OptionsForm(Config cfg, Func<bool, bool> setAutostart, Action apply)
        {
            Text = "InputRouter – opcje";
            Icon = Icon.ExtractAssociatedIcon(Setup.SelfPath);
            Font = SystemFonts.MessageBoxFont;
            AutoScaleMode = AutoScaleMode.Dpi;
            AutoScaleDimensions = new SizeF(96, 96);
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = MinimizeBox = false;
            StartPosition = FormStartPosition.CenterScreen;
            AutoSize = true;
            AutoSizeMode = AutoSizeMode.GrowAndShrink;
            Padding = new Padding(12);

            var host = new TextBox { Text = cfg.Host, Width = 220 };
            var user = new TextBox { Text = cfg.User, Width = 220 };
            var port = new NumericUpDown { Minimum = 1024, Maximum = 65535, Value = Math.Max(1024, cfg.Port), Width = 90 };
            var auto = new CheckBox { Text = "Uruchamiaj z systemem", Checked = cfg.Autostart, AutoSize = true };
            var clip = new CheckBox { Text = "Wspólny schowek (tekst, obrazy, pliki)", Checked = cfg.Clipboard, AutoSize = true };
            var clipMax = new NumericUpDown { Minimum = 1, Maximum = 1000, Value = cfg.ClipboardMaxGb, Width = 90 };
            var install = new Button { Text = "Zainstaluj na drugim komputerze…", AutoSize = true };
            var save = new Button { Text = "Zapisz", AutoSize = true };
            var close = new Button { Text = "Zamknij", AutoSize = true };

            var t = new TableLayoutPanel { ColumnCount = 2, AutoSize = true, Dock = DockStyle.Fill };
            void Row(string label, Control c)
            {
                t.Controls.Add(new Label { Text = label, AutoSize = true, Anchor = AnchorStyles.Left });
                t.Controls.Add(c);
            }
            void Wide(Control c) { t.Controls.Add(c); t.SetColumnSpan(c, 2); }
            Wide(_status);
            Row("Adres drugiego komputera:", host);
            Row("Użytkownik SSH:", user);
            Row("Port:", port);
            Wide(auto);
            Wide(clip);
            Row("Limit kopiowanych plików (GB):", clipMax);
            Wide(install);
            Wide(new Label { AutoSize = true, ForeColor = SystemColors.GrayText, Margin = new Padding(3, 6, 3, 10),
                Text = "Scroll Lock przełącza komputery.\nNiebieska ikona – ten komputer, czerwona – drugi." });
            var buttons = new FlowLayoutPanel { AutoSize = true, FlowDirection = FlowDirection.RightToLeft, Dock = DockStyle.Fill };
            buttons.Controls.Add(close);
            buttons.Controls.Add(save);
            Wide(buttons);
            Controls.Add(t);
            AcceptButton = save;
            CancelButton = close;

            bool Save()
            {
                string h = host.Text.Trim(), u = user.Text.Trim();
                if (!Setup.ValidTarget(h, u))
                {
                    MessageBox.Show(this, "Podaj poprawny adres i nazwę użytkownika.", Text);
                    return false;
                }
                cfg.Host = h; cfg.User = u; cfg.Port = (int)port.Value;
                cfg.Clipboard = clip.Checked; cfg.ClipboardMaxGb = (int)clipMax.Value;
                cfg.Save(Config.UserPath);
                if (auto.Checked != cfg.Autostart && !setAutostart(auto.Checked)) auto.Checked = cfg.Autostart;
                apply();
                return true;
            }
            save.Click += (s, e) => { if (Save()) Close(); };
            close.Click += (s, e) => Close();
            install.Click += (s, e) =>
            {
                if (!Save()) return;
                try { Setup.InstallOnOther(cfg); }
                catch (Exception ex) { MessageBox.Show(this, ex.Message, Text); }
            };
        }

        public void SetStatus(bool ok, string text)
        {
            _status.Text = "● " + text;
            _status.ForeColor = ok ? Color.SeaGreen : Color.Firebrick;
        }
    }
}

using System;
using System.Drawing;
using Forms = System.Windows.Forms;

namespace FenixLink;

/// <summary>Icône de la zone de notification.</summary>
internal sealed class TrayIcon : IDisposable
{
    private readonly Forms.NotifyIcon _icon;
    private readonly Forms.ToolStripMenuItem _toggle;
    private bool _hintShown;

    public TrayIcon(Action open, Action toggleStream, Action exit)
    {
        Icon? ico = null;
        try
        {
            var stream = System.Windows.Application.GetResourceStream(new Uri("pack://application:,,,/Assets/fenixlink.ico"))?.Stream;
            if (stream != null) ico = new Icon(stream, Forms.SystemInformation.SmallIconSize);
        }
        catch { /* repli ci-dessous */ }

        var menu = new Forms.ContextMenuStrip();
        menu.Items.Add("Ouvrir", null, (_, _) => open());
        _toggle = new Forms.ToolStripMenuItem("Passer en direct", null, (_, _) => toggleStream());
        menu.Items.Add(_toggle);
        menu.Items.Add(new Forms.ToolStripSeparator());
        menu.Items.Add("Quitter", null, (_, _) => exit());

        _icon = new Forms.NotifyIcon
        {
            Icon = ico ?? SystemIcons.Application,
            Text = "FenixLink : hors ligne",
            ContextMenuStrip = menu,
            Visible = true,
        };
        _icon.MouseClick += (_, e) => { if (e.Button == Forms.MouseButtons.Left) open(); };
    }

    public void SetLive(bool live, Core.PcRole role)
    {
        if (role == Core.PcRole.Stream)
        {
            _icon.Text = live ? "FenixLink : son partagé" : "FenixLink : partage en pause";
            _toggle.Text = live ? "Mettre le partage en pause" : "Partager le son";
            return;
        }
        _icon.Text = live ? "FenixLink : en direct" : "FenixLink : hors ligne";
        _toggle.Text = live ? "Couper le direct" : "Passer en direct";
    }

    public void NotifyHidden()
    {
        if (_hintShown) return;
        _hintShown = true;
        _icon.ShowBalloonTip(3000, "FenixLink",
            "FenixLink reste ouvert en arrière-plan.",
            Forms.ToolTipIcon.Info);
    }

    public void Dispose()
    {
        _icon.Visible = false;
        _icon.Dispose();
    }
}

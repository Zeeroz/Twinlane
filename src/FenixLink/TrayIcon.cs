using System;
using System.Drawing;
using Forms = System.Windows.Forms;
using static FenixLink.Util.Loc;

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
        if (ico == null && Environment.ProcessPath is string exe && System.IO.File.Exists(exe))
        {
            try { ico = Icon.ExtractAssociatedIcon(exe); } catch { /* ignoré */ }
        }

        var menu = new Forms.ContextMenuStrip();
        menu.Items.Add(T("Ouvrir", "Open"), null, (_, _) => open());
        _toggle = new Forms.ToolStripMenuItem(T("Passer en direct", "Go live"), null, (_, _) => toggleStream());
        menu.Items.Add(_toggle);
        menu.Items.Add(new Forms.ToolStripSeparator());
        menu.Items.Add(T("Quitter", "Quit"), null, (_, _) => exit());

        _icon = new Forms.NotifyIcon
        {
            Icon = ico ?? SystemIcons.Application,
            Text = T("FenixLink : hors ligne", "FenixLink: offline"),
            ContextMenuStrip = menu,
            Visible = true,
        };
        _icon.MouseClick += (_, e) => { if (e.Button == Forms.MouseButtons.Left) open(); };
    }

    public void SetLive(bool live, Core.PcRole role)
    {
        if (role == Core.PcRole.Stream)
        {
            _icon.Text = live ? T("FenixLink : son partagé", "FenixLink: audio shared") : T("FenixLink : partage en pause", "FenixLink: sharing paused");
            _toggle.Text = live ? T("Mettre le partage en pause", "Pause sharing") : T("Partager le son", "Share audio");
            return;
        }
        _icon.Text = live ? T("FenixLink : en direct", "FenixLink: live") : T("FenixLink : hors ligne", "FenixLink: offline");
        _toggle.Text = live ? T("Couper le direct", "Stop streaming") : T("Passer en direct", "Go live");
    }

    public void NotifyHidden()
    {
        if (_hintShown) return;
        _hintShown = true;
        _icon.ShowBalloonTip(3000, "FenixLink",
            T("FenixLink reste ouvert en arrière-plan.", "FenixLink keeps running in the background."),
            Forms.ToolTipIcon.None);
    }

    public void Dispose()
    {
        _icon.Visible = false;
        _icon.Dispose();
    }
}

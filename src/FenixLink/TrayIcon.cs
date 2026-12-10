using System;
using System.Drawing;
using FenixLink.Core;
using Forms = System.Windows.Forms;
using static FenixLink.Util.Loc;

namespace FenixLink;

/// <summary>Icône de la zone de notification : expose chaque commande hors de la fenêtre.</summary>
internal sealed class TrayIcon : IDisposable
{
    private readonly Forms.NotifyIcon _icon;
    private readonly Forms.ToolStripMenuItem _toggle;
    private readonly Forms.ToolStripMenuItem _roleGame;
    private readonly Forms.ToolStripMenuItem _roleStream;
    private bool _hintShown;

    public TrayIcon(Action open, Action toggleStream, Action<PcRole> setRole, Action openSettings, Action exit)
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
        _roleGame = new Forms.ToolStripMenuItem(T("PC de jeu", "Gaming PC"), null, (_, _) => setRole(PcRole.Game));
        _roleStream = new Forms.ToolStripMenuItem(T("PC de stream", "Streaming PC"), null, (_, _) => setRole(PcRole.Stream));
        menu.Items.Add(_roleGame);
        menu.Items.Add(_roleStream);
        menu.Items.Add(T("Réglages", "Settings"), null, (_, _) => openSettings());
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

    public void SetLive(bool live, PcRole role)
    {
        _roleGame.Checked = role == PcRole.Game;
        _roleStream.Checked = role == PcRole.Stream;

        if (role == PcRole.Stream)
        {
            _icon.Text = live ? T("FenixLink : connecté", "FenixLink: connected") : T("FenixLink : son en pause", "FenixLink: audio paused");
            _toggle.Text = live ? T("Mettre le son en pause", "Pause audio") : T("Partager le son", "Share audio");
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

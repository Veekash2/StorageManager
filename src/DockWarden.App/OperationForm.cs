using DockWarden.App.Theme;
using DockWarden.Core.Ops;

namespace DockWarden.App;

/// <summary>Shared layout for Shrink and Repair: an info header, a step list with live status, and action buttons.</summary>
internal abstract class OperationForm : Form
{
    protected readonly TrayContext Ctx;
    protected readonly Label Info = new();
    protected readonly Label Summary = new();
    protected readonly NeonListView StepsList = new() { Dock = DockStyle.Fill };
    protected readonly FlowLayoutPanel Buttons = new();
    protected readonly Panel Extra = new();
    protected bool Busy;

    protected OperationForm(TrayContext ctx, string title, string[] steps)
    {
        Ctx = ctx;
        Text = "DockWarden: " + title;
        BackColor = Neon.Void;
        ForeColor = Neon.Text;
        Font = Neon.Body();
        StartPosition = FormStartPosition.CenterScreen;
        Size = new Size(1000, 700);
        MinimumSize = new Size(820, 560);
        Neon.UseDarkTitleBar(this);

        var root = new GridPanel { Dock = DockStyle.Fill, Padding = new Padding(18, 12, 18, 12) };
        var heading = new Label
        {
            Dock = DockStyle.Top, Height = 40, Text = Neon.Track(title), Font = Neon.Heading(15f),
            ForeColor = Neon.Cyan, BackColor = Color.Transparent,
        };
        Info.Dock = DockStyle.Top;
        Info.Height = 110;
        Info.BackColor = Color.Transparent;
        Info.ForeColor = Neon.Text;
        Info.Font = Neon.Body(9.5f);

        Buttons.Dock = DockStyle.Top;
        Buttons.Height = 48;
        Buttons.BackColor = Color.Transparent;

        Extra.Dock = DockStyle.Top;
        Extra.Height = 0;
        Extra.BackColor = Color.Transparent;

        Summary.Dock = DockStyle.Bottom;
        Summary.Height = 60;
        Summary.BackColor = Color.Transparent;
        Summary.Font = Neon.Light(12f);
        Summary.ForeColor = Neon.Cyan;

        StepsList.Columns.Add("Step", 300);
        StepsList.Columns.Add("Status", 110);
        StepsList.Columns.Add("Detail", 500);
        ResetSteps(steps);

        var listHost = new Panel { Dock = DockStyle.Fill, Padding = new Padding(0, 8, 0, 8), BackColor = Color.Transparent };
        listHost.Controls.Add(StepsList);
        root.Controls.Add(listHost);
        root.Controls.Add(Extra);
        root.Controls.Add(Buttons);
        root.Controls.Add(Info);
        root.Controls.Add(heading);
        root.Controls.Add(Summary);
        Controls.Add(root);

        FormClosing += (_, e) =>
        {
            if (!Busy) return;
            e.Cancel = true;
            Summary.Text = "Still running. Wait for it to finish (closing now could leave Docker half-stopped).";
            Summary.ForeColor = Neon.Orange;
        };
    }

    protected void ResetSteps(string[] steps)
    {
        StepsList.Items.Clear();
        foreach (var s in steps)
        {
            var i = new ListViewItem(s);
            i.SubItems.Add("pending").ForeColor = Neon.TextDim;
            i.SubItems.Add("");
            StepsList.Items.Add(i);
        }
    }

    protected void OnStep(StepUpdate u)
    {
        if (u.Index >= StepsList.Items.Count) return;
        var row = StepsList.Items[u.Index];
        row.SubItems[1].Text = u.Status.ToString().ToLowerInvariant();
        row.SubItems[1].ForeColor = u.Status switch
        {
            StepStatus.Running => Neon.Cyan,
            StepStatus.Done => Neon.Green,
            StepStatus.Warning => Neon.Amber,
            StepStatus.Failed => Neon.Red,
            _ => Neon.TextDim,
        };
        row.SubItems[2].Text = u.Detail;
        row.ToolTipText = u.Detail;
        StepsList.Invalidate();
    }

    protected void SetBusy(bool busy)
    {
        Busy = busy;
        UseWaitCursor = busy;
        foreach (Control c in Buttons.Controls) c.Enabled = !busy && ButtonEnabled(c);
        if (busy) Ctx.BeginMaintenance(); else Ctx.EndMaintenance();
    }

    protected virtual bool ButtonEnabled(Control button) => true;
}

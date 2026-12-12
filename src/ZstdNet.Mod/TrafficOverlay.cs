#if CLIENT
using Barotrauma;
using Barotrauma.Networking;
using HarmonyLib;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using Microsoft.Xna.Framework.Input;
using ZstdNet.Core;

namespace ZstdNet;

internal sealed class TrafficOverlay : IDisposable
{
    private static TrafficOverlay? active;
    private NetworkConnection? connection;
    private bool visible;
    private bool p2p, negotiated, downstream;
    private LanguageIdentifier language = LanguageIdentifier.None;
    private OverlayText text = OverlayText.For("English");
    private string status = "";
    private string? encodeCost, decodeCost;
    private string timing = "";
    private readonly string[,] rows = new string[4, 4];
    private readonly int[] columnWidths = new int[4];
    private int measuredLine, width;

    internal static TrafficOverlay? Install(Harmony harmony)
    {
        try
        {
            var draw = AccessTools.DeclaredMethod(typeof(GUI), nameof(GUI.Draw), new[] { typeof(Camera), typeof(SpriteBatch) });
            harmony.Patch(draw, postfix: new HarmonyMethod(typeof(TrafficOverlay), nameof(DrawPostfix)));
            return active = new TrafficOverlay();
        }
        catch (Exception error)
        {
            Console.WriteLine($"[ZstdNet] Overlay unavailable: {error.Message}");
            return null;
        }
    }

    internal void UpdateInput()
    {
        if (GameMain.WindowActive && PlayerInput.KeyHit(Keys.F1)) visible = !visible;
        if (visible && (rows[0, 0] == null || language != GameSettings.CurrentConfig.Language))
        {
            language = GameSettings.CurrentConfig.Language;
            text = OverlayText.For(language.ToString());
            rows[0, 0] = "KiB/s";
            rows[0, 1] = text.Raw;
            rows[0, 2] = text.Processed;
            rows[0, 3] = text.Saved;
            rows[1, 0] = text.Upload;
            rows[2, 0] = text.Download;
            rows[3, 0] = text.Total;
            UpdateLabels();
        }
    }

    private void UpdateLabels()
    {
        if (connection == null) status = p2p ? text.PeerToPeer : text.Offline;
        else if (encodeCost == null) status = text.Sampling;
        else status = negotiated ? text.Both : downstream ? text.ReceiveOnly : text.Inactive;
        if (p2p && connection != null) status = $"P2P · {status}";
        timing = encodeCost == null ? "" : string.Format(text.Timing, encodeCost, decodeCost);
        measuredLine = 0;
    }

    internal bool SetConnection(NetworkConnection? current, bool isP2P)
    {
        if (ReferenceEquals(current, connection) && p2p == isP2P) return false;
        connection = current;
        p2p = isP2P;
        encodeCost = decodeCost = null;
        UpdateLabels();
        return true;
    }

    internal void Refresh(TrafficSnapshot sent, TrafficSnapshot received, double seconds, bool negotiated, bool downstream)
    {
        this.negotiated = negotiated;
        this.downstream = downstream;
        void Row(int index, TrafficSnapshot sample)
        {
            rows[index, 1] = (sample.RawBytes / seconds / 1024).ToString("F2");
            rows[index, 2] = (sample.ProcessedBytes / seconds / 1024).ToString("F2");
            rows[index, 3] = sample.RawBytes == 0 ? "--" : $"{sample.SavingPercent:F1}%";
        }
        Row(1, sent);
        Row(2, received);
        Row(3, sent + received);
        static string Cost(TrafficSnapshot s) => s.CodecCalls == 0 ? "--" : $"{s.AverageMicroseconds:F1}";
        encodeCost = Cost(sent);
        decodeCost = Cost(received);
        UpdateLabels();
    }

    private static void DrawPostfix(SpriteBatch __1)
    {
        if (active is not { visible: true } panel || GUI.DisableHUD) return;
        try { panel.Draw(__1); }
        catch (Exception error)
        {
            panel.visible = false;
            Console.WriteLine($"[ZstdNet] Overlay hidden: {error.Message}");
        }
    }

    private void Measure(GUIFont font, int line, int pad)
    {
        int Size(string value) => (int)Math.Ceiling(font.MeasureString(value).X);
        width = Math.Max(line * 15, Size("ZstdNet") + Size(status) + 4 * pad);
        if (timing.Length > 0)
        {
            int tableWidth = 2 * pad;
            for (int column = 0; column < 4; column++)
            {
                int cell = 0;
                for (int row = 0; row < 4; row++) cell = Math.Max(cell, Size(rows[row, column]));
                columnWidths[column] = cell;
                tableWidth += cell;
            }
            width = Math.Max(width, Math.Max(tableWidth + 3 * pad, Size(timing) + 2 * pad));
            int gap = (width - tableWidth) / 3;
            for (int i = 1; i < 4; i++) columnWidths[i] += columnWidths[i - 1] + gap;
        }
        measuredLine = line;
    }

    private void Draw(SpriteBatch batch)
    {
        var font = GUIStyle.SmallFont;
        int line = (int)Math.Ceiling(font.LineHeight * 1.35f);
        if (line < 1) return;
        int pad = line / 2;
        if (measuredLine != line) Measure(font, line, pad);
        int height = timing.Length == 0 ? line + 2 * pad : line * 6 + 3 * pad;
        int left = GameMain.GraphicsWidth - width - pad * 2;
        int top = GameMain.GraphicsHeight / 4;
        var cyan = new Color(120, 228, 219);
        var muted = new Color(183, 202, 210);
        void Text(string text, int x, int y, Color color, bool right = false)
        {
            if (right) x -= (int)Math.Ceiling(font.MeasureString(text).X);
            GUI.DrawString(batch, new Vector2(left + x, top + y), text, color, font: font);
        }
        GUI.DrawRectangle(batch, new Rectangle(left, top, width, height), new Color(9, 21, 29) * 0.93f, true);
        GUI.DrawRectangle(batch, new Rectangle(left, top, width, 2), cyan, true);
        Text("ZstdNet", pad, pad, Color.White);
        Text(status, width - pad, pad, cyan, true);
        if (timing.Length == 0) return;
        for (int i = 0; i < 4; i++)
        {
            int y = pad + (i + 1) * line;
            var color = i == 0 ? muted : i == 3 ? cyan : Color.White;
            Text(rows[i, 0], pad, y, color);
            Text(rows[i, 1], pad + columnWidths[1], y, color, true);
            Text(rows[i, 2], pad + columnWidths[2], y, color, true);
            Text(rows[i, 3], width - pad, y, color, true);
        }
        GUI.DrawRectangle(batch, new Rectangle(left + pad, top + 5 * line + pad, width - 2 * pad, 1), muted * 0.4f, true);
        Text(timing, pad, 5 * line + 2 * pad, muted);
    }

    public void Dispose()
    {
        if (ReferenceEquals(this, active)) active = null;
    }
}
#endif

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using ExileCore;
using ExileCore.PoEMemory;
using ExileCore.PoEMemory.MemoryObjects;
using ExileCore.PoEMemory.Models;
using RectangleF = SharpDX.RectangleF;
using Vector2 = System.Numerics.Vector2;

namespace TradeUtils;

public partial class TradeUtils
{
    // Currency Exchange specific fields
    private readonly ConcurrentDictionary<RectangleF, bool?> _currencyExchangeMouseStateForRect = new();
    private bool _currencyExchangeButtonImageLoaded = false;
    private bool _currencyExchangeImageLoadAttempted = false;

    // Throttles missing-input diagnostic logs so they never spam every frame.
    private DateTime _currencyExchangeInputMissingLastLog = DateTime.MinValue;

    // Guards against overlapping auto-fill tasks if the button is double-clicked.
    private int _ceAutoFillRunning = 0;

    // Cached panel & UI layout (resolved from live UI tree instead of broken ExileCore panel offsets).
    private Element _ceFallbackPanelCache;
    private DateTime _ceFallbackPanelCacheAt = DateTime.MinValue;
    private CeUiLayout _ceLayoutCache;
    private DateTime _ceLayoutCacheAt = DateTime.MinValue;

    private sealed class CeUiLayout
    {
        public Element Panel;
        public Element OfferedCountInput;
        public Element WantedCountInput;
        public Element OfferedSlot;
        public Element WantedSlot;
        public Element MarketRatioElement;
        public Element PlaceOrderButton;
    }

    private readonly struct CeInputCandidate
    {
        public CeInputCandidate(Element el, RectangleF rect, int depth, bool hasDigits)
        {
            El = el;
            Rect = rect;
            Depth = depth;
            HasDigits = hasDigits;
        }

        public Element El { get; }
        public RectangleF Rect { get; }
        public int Depth { get; }
        public bool HasDigits { get; }
    }

    partial void InitializeCurrencyExchange()
    {
        try
        {
            LogMessage("=== Currency Exchange Initialization Started ===");
            EnsureCurrencyExchangeButtonImage();
            LogMessage("=== Currency Exchange Initialization Complete ===");
            LogMessage("Configuration:");
            LogMessage($"  - Debug Mode: {Settings.LiveSearch.General.DebugMode.Value}");
            LogMessage($"  - Auto Undercut: {CurrencyExchangeSettings.AutoUndercut.Value}");
            LogMessage($"  - Undercut Amount: {UndercutAmount}");
        }
        catch (Exception ex)
        {
            LogError($"Failed to initialize Currency Exchange: {ex.Message}");
        }
    }

    private void EnsureCurrencyExchangeButtonImage()
    {
        if (_currencyExchangeButtonImageLoaded || _currencyExchangeImageLoadAttempted)
            return;

        _currencyExchangeImageLoadAttempted = true;
        try
        {
            var imagePath = System.IO.Path.Combine(DirectoryFullName, "Images", "pick.png");
            if (System.IO.File.Exists(imagePath))
            {
                Graphics.InitImage("pick.png", false);
                _currencyExchangeButtonImageLoaded = true;
                LogMessage("✓ Button image loaded for Currency Exchange");
            }
        }
        catch (Exception ex)
        {
            LogError($"Failed to load Currency Exchange button image: {ex.Message}");
        }
    }

    partial void RenderCurrencyExchange()
    {
        try
        {
            EnsureCurrencyExchangeButtonImage();

            var panel = ResolveCePanel();
            if (panel == null)
            {
                return;
            }

            if (IsCurrencyExchangeSelectorVisible(panel))
            {
                return;
            }

            var layout = ResolveCeUiLayout(panel, forceRefresh: false);
            var offeredItemCountInput = layout?.OfferedCountInput;
            if (offeredItemCountInput == null)
            {
                if ((DateTime.Now - _currencyExchangeInputMissingLastLog).TotalSeconds > 15)
                {
                    _currencyExchangeInputMissingLastLog = DateTime.Now;
                    LogError("CurrencyExchange: Exchange panel is visible, but could not locate the 'I Have' count input field in the UI tree.");
                }
                return;
            }

            RectangleF inputRect;
            try
            {
                inputRect = offeredItemCountInput.GetClientRectCache;
            }
            catch
            {
                _ceLayoutCache = null;
                return;
            }

            if (inputRect.Width <= 0 || inputRect.Height <= 0)
            {
                return;
            }

            // Calculate button position: centered above the 'I Have' (offered) input field
            const int buttonSize = 37;
            var buttonX = inputRect.X + (inputRect.Width - buttonSize) / 2f;
            var buttonY = inputRect.Y - buttonSize - 2f;
            var buttonRect = new RectangleF(buttonX, buttonY, buttonSize, buttonSize);

            if (_currencyExchangeButtonImageLoaded)
            {
                Graphics.DrawImage("pick.png", buttonRect);
            }
            else
            {
                Graphics.DrawBox(buttonRect, SharpDX.Color.Orange);
                Graphics.DrawFrame(buttonRect, SharpDX.Color.Black, 1);
                Graphics.DrawText("AUTO", new Vector2(buttonRect.X + 3, buttonRect.Y + 11), SharpDX.Color.Black);
            }

            if (IsCurrencyExchangeButtonPressed(buttonRect))
            {
                if (Interlocked.Exchange(ref _ceAutoFillRunning, 1) == 1)
                    return;

                LogMessage("🔘 CURRENCY EXCHANGE: Button pressed!");
                _ = Task.Run(async () =>
                {
                    try
                    {
                        var waited = 0;
                        while (System.Windows.Forms.Control.MouseButtons == System.Windows.Forms.MouseButtons.Left && waited < 2000)
                        {
                            await Task.Delay(10);
                            waited += 10;
                        }

                        await AutoFillCurrencyExchange();
                    }
                    finally
                    {
                        Interlocked.Exchange(ref _ceAutoFillRunning, 0);
                    }
                });
            }
        }
        catch (Exception ex)
        {
            LogError($"Error rendering Currency Exchange: {ex.Message}");
        }
    }

    partial void AreaChangeCurrencyExchange(AreaInstance area)
    {
        _ceFallbackPanelCache = null;
        _ceLayoutCache = null;
    }

    partial void DisposeCurrencyExchange()
    {
        try
        {
            LogMessage("Currency Exchange: Disposing...");
            _ceFallbackPanelCache = null;
            _ceLayoutCache = null;
            LogMessage("Currency Exchange: Disposed successfully");
        }
        catch (Exception ex)
        {
            LogError($"Error disposing Currency Exchange: {ex.Message}");
        }
    }

    partial void TickCurrencyExchange()
    {
    }

    /// <summary>
    /// Resolves the live Currency Exchange panel element via:
    /// 1) TradeUtils.ExchangeCollect's validated FindCurrencyExchangePanel() shape check
    /// 2) ExileCore's typed IngameUi.CurrencyExchangePanel (only when visible and non-fullscreen)
    /// 3) Recursive tree fallback inside UIRoot->[1] looking for "place order" + exchange controls
    /// </summary>
    private Element ResolveCePanel()
    {
        try
        {
            var panel = FindCurrencyExchangePanel();
            if (panel != null && CeSafeIsVisible(panel))
                return panel;
        }
        catch { }

        var typed = TryGetValidTypedCePanel(out _, out _);
        if (typed != null)
            return typed;

        var cached = _ceFallbackPanelCache;
        if (cached != null && (DateTime.Now - _ceFallbackPanelCacheAt).TotalMilliseconds < 500)
        {
            try
            {
                if (cached.IsVisibleLocal)
                {
                    var r = cached.GetClientRectCache;
                    if (r.Width > 200 && r.Height > 200)
                        return cached;
                }
            }
            catch { }
        }

        _ceFallbackPanelCache = null;

        try
        {
            var layer = GameController?.IngameState?.UIRoot?.Children?[1];
            var children = layer?.Children;
            if (children == null) return null;

            float maxScreenW = 99999f;
            try
            {
                var win = GameController.Window.GetWindowRectangleTimeCache;
                if (win.Width > 100) maxScreenW = win.Width * 0.95f;
            }
            catch { }

            foreach (var candidate in children)
            {
                if (candidate == null) continue;
                try
                {
                    if (!candidate.IsVisibleLocal || candidate.ChildCount < 10) continue;
                    var rect = candidate.GetClientRectCache;
                    if (rect.Width < 300 || rect.Height < 300 || rect.Width > maxScreenW) continue;

                    if (CeHasPlaceOrderAndExchangeMarkers(candidate))
                    {
                        _ceFallbackPanelCache = candidate;
                        _ceFallbackPanelCacheAt = DateTime.Now;
                        return candidate;
                    }
                }
                catch { }
            }
        }
        catch (Exception ex)
        {
            LogDebug($"CurrencyExchange: fallback panel scan failed ({ex.Message})");
        }

        return null;
    }

    private Element TryGetValidTypedCePanel(out Element offeredInput, out Element wantedInput)
    {
        offeredInput = null;
        wantedInput = null;

        try
        {
            var typed = GameController?.IngameState?.IngameUi?.CurrencyExchangePanel;
            if (typed == null || !typed.IsVisible) return null;

            var rect = typed.GetClientRectCache;
            if (rect.Width < 250 || rect.Height < 250) return null;

            var win = GameController.Window.GetWindowRectangleTimeCache;
            if (win.Width > 100 && rect.Width >= win.Width * 0.95f && rect.Height >= win.Height * 0.95f)
                return null;

            offeredInput = typed.OfferedItemCountInput;
            wantedInput = typed.WantedItemCountInput;
            if (offeredInput == null && wantedInput == null)
                return null;

            return typed;
        }
        catch
        {
            offeredInput = null;
            wantedInput = null;
            return null;
        }
    }

    private static bool CeHasPlaceOrderAndExchangeMarkers(Element root)
    {
        bool hasPlaceOrder = false;
        bool hasExchangeMarker = false;

        CeWalkVisibleTree(root, 5, el =>
        {
            var t = CeGetElementText(el);
            if (string.IsNullOrWhiteSpace(t)) return false;

            if (t.IndexOf("place order", StringComparison.OrdinalIgnoreCase) >= 0)
                hasPlaceOrder = true;
            else if (t.IndexOf("market ratio", StringComparison.OrdinalIgnoreCase) >= 0 ||
                     t.IndexOf("current orders", StringComparison.OrdinalIgnoreCase) >= 0 ||
                     t.Equals("I Want", StringComparison.OrdinalIgnoreCase) ||
                     t.Equals("I Have", StringComparison.OrdinalIgnoreCase))
                hasExchangeMarker = true;

            return hasPlaceOrder && hasExchangeMarker;
        });

        return hasPlaceOrder && hasExchangeMarker;
    }

    private CeUiLayout ResolveCeUiLayout(Element panel, bool forceRefresh)
    {
        if (panel == null) return null;

        if (!forceRefresh && _ceLayoutCache != null && (DateTime.Now - _ceLayoutCacheAt).TotalMilliseconds < 200)
        {
            try
            {
                if (_ceLayoutCache.Panel != null &&
                    _ceLayoutCache.Panel.Address == panel.Address &&
                    _ceLayoutCache.OfferedCountInput != null &&
                    CeSafeIsVisible(_ceLayoutCache.OfferedCountInput))
                {
                    return _ceLayoutCache;
                }
            }
            catch { }
        }

        var layout = new CeUiLayout { Panel = panel };

        // Fast path: if typed ExileCore panel happens to be healthy on this patch, use its direct input refs.
        try
        {
            var typed = TryGetValidTypedCePanel(out var typedOffered, out var typedWanted);
            if (typed != null && typedOffered != null && typedWanted != null)
            {
                layout.OfferedCountInput = typedOffered;
                layout.WantedCountInput = typedWanted;
            }
        }
        catch { }

        // Always locate Market Ratio and Place Order via the live tree (since child indices shifted in 3.28+).
        layout.PlaceOrderButton = FindCePlaceOrderButton(panel);
        layout.MarketRatioElement = FindCeMarketRatioElement(panel);

        RectangleF panelRect;
        try { panelRect = panel.GetClientRectCache; }
        catch { return layout; }

        if (panelRect.Width <= 0 || panelRect.Height <= 0)
            return layout;

        float formBottomY = panelRect.Y + panelRect.Height * 0.58f;
        if (layout.PlaceOrderButton != null)
        {
            try
            {
                var pr = layout.PlaceOrderButton.GetClientRectCache;
                if (pr.Y > panelRect.Y + 40 && pr.Width > 0)
                    formBottomY = Math.Min(formBottomY, pr.Y + 8f);
            }
            catch { }
        }
        else if (layout.MarketRatioElement != null)
        {
            try
            {
                var mr = layout.MarketRatioElement.GetClientRectCache;
                if (mr.Y > panelRect.Y + 40 && mr.Width > 0)
                    formBottomY = Math.Min(formBottomY, mr.Y + mr.Height + 60f);
            }
            catch { }
        }

        // Collect upper-section labels ("I Want" / "I Have"), horizontal numeric inputs, and square item slots.
        Element wantLabel = null;
        Element haveLabel = null;
        var inputCandidates = new List<CeInputCandidate>();
        var slotCandidates = new List<CeInputCandidate>();

        float minInputW = Math.Max(45f, panelRect.Width * 0.055f);
        float maxInputW = panelRect.Width * 0.34f;
        float minInputH = Math.Max(16f, panelRect.Height * 0.018f);
        float maxInputH = panelRect.Height * 0.085f;
        float topFloorY = panelRect.Y + panelRect.Height * 0.04f;

        CeWalkVisibleTree(panel, 7, (el, depth) =>
        {
            if (el.Address == panel.Address) return false;

            RectangleF rect;
            try { rect = el.GetClientRectCache; }
            catch { return false; }

            if (rect.Width <= 0 || rect.Height <= 0) return false;
            if (rect.Y < topFloorY || rect.Y + rect.Height > formBottomY) return false;
            if (rect.X < panelRect.X - 10 || rect.X + rect.Width > panelRect.X + panelRect.Width + 10) return false;

            var text = CeGetElementText(el)?.Trim();

            if (!string.IsNullOrEmpty(text))
            {
                if (text.Equals("I Want", StringComparison.OrdinalIgnoreCase) && wantLabel == null)
                    wantLabel = el;
                else if (text.Equals("I Have", StringComparison.OrdinalIgnoreCase) && haveLabel == null)
                    haveLabel = el;
            }

            if (!string.IsNullOrEmpty(text) &&
                (text.IndexOf("place order", StringComparison.OrdinalIgnoreCase) >= 0 ||
                 text.IndexOf("market ratio", StringComparison.OrdinalIgnoreCase) >= 0 ||
                 text.Equals("I Want", StringComparison.OrdinalIgnoreCase) ||
                 text.Equals("I Have", StringComparison.OrdinalIgnoreCase)))
            {
                return false;
            }

            if (rect.Width >= minInputW && rect.Width <= maxInputW &&
                rect.Height >= minInputH && rect.Height <= maxInputH &&
                rect.Width >= rect.Height * 1.55f)
            {
                if (CeLooksLikeNumericInput(el, out bool hasDigits))
                {
                    inputCandidates.Add(new CeInputCandidate(el, rect, depth, hasDigits));
                }
            }

            if (rect.Width >= 42f && rect.Width <= 140f &&
                rect.Height >= 42f && rect.Height <= 140f)
            {
                var aspect = rect.Width / rect.Height;
                if (aspect >= 0.72f && aspect <= 1.38f)
                {
                    slotCandidates.Add(new CeInputCandidate(el, rect, depth, false));
                }
            }

            return false;
        });

        var dedupedInputs = CeDeduplicateRects(inputCandidates);

        if (layout.OfferedCountInput == null || layout.WantedCountInput == null)
        {
            if (CeTryPickInputPair(dedupedInputs, wantLabel, haveLabel, panelRect, out var wantInput, out var haveInput))
            {
                layout.WantedCountInput ??= wantInput;
                layout.OfferedCountInput ??= haveInput;
            }
        }

        var dedupedSlots = CeDeduplicateRects(slotCandidates);
        CeAssignSlots(dedupedSlots, layout, wantLabel, haveLabel, panelRect);

        _ceLayoutCache = layout;
        _ceLayoutCacheAt = DateTime.Now;
        return layout;
    }

    private static List<CeInputCandidate> CeDeduplicateRects(List<CeInputCandidate> items)
    {
        var result = new List<CeInputCandidate>();
        foreach (var item in items.OrderByDescending(i => i.HasDigits).ThenBy(i => i.Depth).ThenByDescending(i => i.Rect.Width * i.Rect.Height))
        {
            bool overlapsExisting = false;
            var cx = item.Rect.X + item.Rect.Width / 2f;
            var cy = item.Rect.Y + item.Rect.Height / 2f;

            foreach (var existing in result)
            {
                var exCx = existing.Rect.X + existing.Rect.Width / 2f;
                var exCy = existing.Rect.Y + existing.Rect.Height / 2f;
                if (Math.Abs(cx - exCx) < Math.Max(12f, existing.Rect.Width * 0.35f) &&
                    Math.Abs(cy - exCy) < Math.Max(10f, existing.Rect.Height * 0.45f))
                {
                    overlapsExisting = true;
                    break;
                }
            }

            if (!overlapsExisting)
                result.Add(item);
        }

        return result;
    }

    private static bool CeTryPickInputPair(
        List<CeInputCandidate> candidates,
        Element wantLabel,
        Element haveLabel,
        RectangleF panelRect,
        out Element wantInput,
        out Element haveInput)
    {
        wantInput = null;
        haveInput = null;

        if (candidates.Count < 2)
            return false;

        CeInputCandidate bestA = default;
        CeInputCandidate bestB = default;
        float bestScore = float.MaxValue;

        for (int i = 0; i < candidates.Count; i++)
        {
            for (int j = i + 1; j < candidates.Count; j++)
            {
                var a = candidates[i];
                var b = candidates[j];

                var dy = Math.Abs(a.Rect.Y - b.Rect.Y);
                var dx = Math.Abs(a.Rect.X - b.Rect.X);
                var dw = Math.Abs(a.Rect.Width - b.Rect.Width);
                var dh = Math.Abs(a.Rect.Height - b.Rect.Height);

                if (dw > 28f || dh > 14f) continue;

                bool horizontalPair = dy <= 30f && dx >= Math.Min(a.Rect.Width, b.Rect.Width) * 0.8f;
                bool verticalPair = dx <= 30f && dy >= Math.Min(a.Rect.Height, b.Rect.Height) * 1.1f;
                if (!horizontalPair && !verticalPair) continue;

                float score = dw * 2f + dh * 3f + (horizontalPair ? dy : dx * 0.5f);
                score += (a.Rect.Y - panelRect.Y) * 0.05f;

                // Strongly prefer pairs containing actual digits (PoE pre-fills "0"/"1" or counts).
                if (a.HasDigits && b.HasDigits) score -= 2000f;
                else if (a.HasDigits || b.HasDigits) score -= 1000f;

                if (score < bestScore)
                {
                    bestScore = score;
                    bestA = a;
                    bestB = b;
                }
            }
        }

        if (bestA.El == null || bestB.El == null)
            return false;

        if (wantLabel != null && haveLabel != null)
        {
            try
            {
                var wCenter = wantLabel.GetClientRectCache.Center;
                var hCenter = haveLabel.GetClientRectCache.Center;
                var aCenter = bestA.Rect.Center;
                var bCenter = bestB.Rect.Center;

                float dAW = Vector2.DistanceSquared(new Vector2(aCenter.X, aCenter.Y), new Vector2(wCenter.X, wCenter.Y));
                float dAH = Vector2.DistanceSquared(new Vector2(aCenter.X, aCenter.Y), new Vector2(hCenter.X, hCenter.Y));
                float dBW = Vector2.DistanceSquared(new Vector2(bCenter.X, bCenter.Y), new Vector2(wCenter.X, wCenter.Y));
                float dBH = Vector2.DistanceSquared(new Vector2(bCenter.X, bCenter.Y), new Vector2(hCenter.X, hCenter.Y));

                if (dAW + dBH <= dBW + dAH)
                {
                    wantInput = bestA.El;
                    haveInput = bestB.El;
                }
                else
                {
                    wantInput = bestB.El;
                    haveInput = bestA.El;
                }
                return true;
            }
            catch { }
        }

        if (Math.Abs(bestA.Rect.X - bestB.Rect.X) > 30f)
        {
            if (bestA.Rect.X < bestB.Rect.X)
            {
                wantInput = bestA.El;
                haveInput = bestB.El;
            }
            else
            {
                wantInput = bestB.El;
                haveInput = bestA.El;
            }
        }
        else
        {
            if (bestA.Rect.Y < bestB.Rect.Y)
            {
                wantInput = bestA.El;
                haveInput = bestB.El;
            }
            else
            {
                wantInput = bestB.El;
                haveInput = bestA.El;
            }
        }

        return true;
    }

    private static void CeAssignSlots(
        List<CeInputCandidate> slots,
        CeUiLayout layout,
        Element wantLabel,
        Element haveLabel,
        RectangleF panelRect)
    {
        if (slots.Count == 0) return;

        Vector2 wantAnchor;
        Vector2 haveAnchor;
        bool hasAnchors = false;

        if (layout.WantedCountInput != null && layout.OfferedCountInput != null)
        {
            try
            {
                var wr = layout.WantedCountInput.GetClientRectCache;
                var hr = layout.OfferedCountInput.GetClientRectCache;
                wantAnchor = new Vector2(wr.Center.X, wr.Center.Y);
                haveAnchor = new Vector2(hr.Center.X, hr.Center.Y);
                hasAnchors = true;
            }
            catch
            {
                wantAnchor = default;
                haveAnchor = default;
            }
        }
        else if (wantLabel != null && haveLabel != null)
        {
            try
            {
                var wr = wantLabel.GetClientRectCache;
                var hr = haveLabel.GetClientRectCache;
                wantAnchor = new Vector2(wr.Center.X, wr.Center.Y);
                haveAnchor = new Vector2(hr.Center.X, hr.Center.Y);
                hasAnchors = true;
            }
            catch
            {
                wantAnchor = default;
                haveAnchor = default;
            }
        }
        else
        {
            wantAnchor = default;
            haveAnchor = default;
        }

        if (!hasAnchors)
        {
            wantAnchor = new Vector2(panelRect.X + panelRect.Width * 0.25f, panelRect.Y + panelRect.Height * 0.25f);
            haveAnchor = new Vector2(panelRect.X + panelRect.Width * 0.75f, panelRect.Y + panelRect.Height * 0.25f);
        }

        Element bestWantSlot = null;
        Element bestHaveSlot = null;
        float bestPairScore = float.MaxValue;

        for (int i = 0; i < slots.Count; i++)
        {
            for (int j = i + 1; j < slots.Count; j++)
            {
                var a = slots[i];
                var b = slots[j];

                if (Math.Abs(a.Rect.Width - b.Rect.Width) > 16f || Math.Abs(a.Rect.Height - b.Rect.Height) > 16f)
                    continue;
                if (Math.Abs(a.Rect.Y - b.Rect.Y) > 40f && Math.Abs(a.Rect.X - b.Rect.X) > 40f)
                    continue;

                var ac = new Vector2(a.Rect.Center.X, a.Rect.Center.Y);
                var bc = new Vector2(b.Rect.Center.X, b.Rect.Center.Y);

                float scoreAB = Vector2.Distance(ac, wantAnchor) + Vector2.Distance(bc, haveAnchor);
                float scoreBA = Vector2.Distance(bc, wantAnchor) + Vector2.Distance(ac, haveAnchor);

                if (scoreAB < bestPairScore)
                {
                    bestPairScore = scoreAB;
                    bestWantSlot = a.El;
                    bestHaveSlot = b.El;
                }
                if (scoreBA < bestPairScore)
                {
                    bestPairScore = scoreBA;
                    bestWantSlot = b.El;
                    bestHaveSlot = a.El;
                }
            }
        }

        layout.WantedSlot = bestWantSlot;
        layout.OfferedSlot = bestHaveSlot;
    }

    private static bool CeLooksLikeNumericInput(Element el, out bool hasDigits)
    {
        hasDigits = false;
        if (el == null) return false;

        try
        {
            if (el.ChildCount > 4) return false;
        }
        catch { return false; }

        var directText = CeGetElementText(el)?.Trim();
        if (!string.IsNullOrEmpty(directText))
            return CeIsPlainNumericString(directText, out hasDigits);

        try
        {
            var children = el.Children;
            if (children != null)
            {
                int textChildren = 0;
                foreach (var ch in children)
                {
                    if (ch == null || !CeSafeIsVisible(ch)) continue;
                    var ct = CeGetElementText(ch)?.Trim();
                    if (!string.IsNullOrEmpty(ct))
                    {
                        textChildren++;
                        if (!CeIsPlainNumericString(ct, out bool childHasDigits))
                            return false;
                        if (childHasDigits) hasDigits = true;
                    }
                }
                if (textChildren == 1 && hasDigits)
                    return true;
                if (textChildren == 0 && el.ChildCount is >= 1 and <= 2)
                    return true;
            }
        }
        catch { }

        return false;
    }

    private static bool CeIsPlainNumericString(string s, out bool hasDigits)
    {
        hasDigits = false;
        if (string.IsNullOrWhiteSpace(s)) return true;
        if (s.Length > 16) return false;

        foreach (var c in s)
        {
            if (c >= '0' && c <= '9') { hasDigits = true; continue; }
            if (c == ',' || c == '.' || c == ' ') continue;
            return false;
        }
        return hasDigits;
    }

    /// <summary>
    /// Main auto-fill logic for Currency Exchange
    /// </summary>
    private async Task AutoFillCurrencyExchange()
    {
        try
        {
            LogMessage("💱 CURRENCY EXCHANGE: Starting auto-fill...");

            var panel = ResolveCePanel();
            if (panel == null)
            {
                LogMessage("⚠️ Currency Exchange panel not visible");
                return;
            }

            var layout = ResolveCeUiLayout(panel, forceRefresh: true);
            if (layout?.OfferedCountInput == null || layout.WantedCountInput == null)
            {
                LogMessage("⚠️ Could not locate Currency Exchange amount input fields");
                return;
            }

            var offeredItemName = await ResolveExchangeItemBaseNameAsync(panel, layout, isOffered: true);
            if (string.IsNullOrWhiteSpace(offeredItemName))
            {
                LogMessage("⚠️ No offered item type detected - please select what you're selling in 'I Have' first");
                return;
            }

            var wantedItemName = await ResolveExchangeItemBaseNameAsync(panel, layout, isOffered: false);

            LogMessage($"📊 Offered Item ('I Have'): {offeredItemName}");
            if (!string.IsNullOrWhiteSpace(wantedItemName))
                LogMessage($"📊 Wanted Item ('I Want'): {wantedItemName}");

            int totalOfferedAmount = GetTotalItemAmount(offeredItemName);
            LogMessage($"📦 Total {offeredItemName} in inventory: {totalOfferedAmount}");

            if (totalOfferedAmount == 0)
            {
                LogMessage("⚠️ No items found in inventory");
                return;
            }

            var bestRatio = await GetBestMakerOrderRatio(panel, layout);
            if (!bestRatio.HasValue)
            {
                LogMessage("⚠️ Could not determine best maker order ratio - aborting");
                LogMessage("💡 Make sure both currencies are selected and try hovering Market Ratio once");
                return;
            }

            LogMessage($"💰 Best maker order ratio: {bestRatio.Value:F4} (they give 1, we give {bestRatio.Value:F2})");

            int wantedAmount;
            int offeredAmount = totalOfferedAmount;

            if (CurrencyExchangeSettings.AutoUndercut.Value)
            {
                int batches = (int)Math.Floor(totalOfferedAmount / bestRatio.Value);
                if (batches > 1)
                {
                    wantedAmount = batches - 1;
                    LogMessage($"📉 Undercutting: {batches} batches → {wantedAmount} wanted (ratio: {wantedAmount}:{offeredAmount})");
                }
                else
                {
                    wantedAmount = Math.Max(1, (int)Math.Floor(totalOfferedAmount / bestRatio.Value));
                    LogMessage($"⚠️ Not enough for batch undercut, using direct ratio: {wantedAmount}:{offeredAmount}");
                }
            }
            else
            {
                wantedAmount = Math.Max(1, (int)Math.Floor(totalOfferedAmount / bestRatio.Value));
                LogMessage($"📊 Matching maker ratio: {wantedAmount}:{offeredAmount}");
            }

            wantedAmount = Math.Max(1, wantedAmount);

            LogMessage($"💱 Final trade: {offeredAmount} {offeredItemName} → {wantedAmount} {wantedItemName ?? "Wanted Item"}");
            LogMessage($"📊 Effective ratio: {wantedAmount}:{offeredAmount} (they give {wantedAmount}, we give {offeredAmount})");

            await FillOfferedAmountField(layout.OfferedCountInput, offeredAmount);
            await FillWantedAmountField(layout.WantedCountInput, wantedAmount);

            if (CurrencyExchangeSettings.AutoClickPlaceOrder.Value)
            {
                await ClickPlaceOrderButton(layout.PlaceOrderButton ?? FindCePlaceOrderButton(panel));
            }

            LogMessage("✅ Currency Exchange auto-fill complete");
        }
        catch (Exception ex)
        {
            LogError($"❌ Currency Exchange auto-fill failed: {ex.Message}");
            LogError($"StackTrace: {ex.StackTrace}");
        }
    }

    private async Task<string> ResolveExchangeItemBaseNameAsync(Element panel, CeUiLayout layout, bool isOffered)
    {
        // 1) Try ExileCore's typed panel properties first (works when offsets are up to date)
        try
        {
            var typed = GameController?.IngameState?.IngameUi?.CurrencyExchangePanel;
            if (typed != null && typed.IsVisible)
            {
                var typedBase = isOffered ? typed.OfferedItemType?.BaseName : typed.WantedItemType?.BaseName;
                if (!string.IsNullOrWhiteSpace(typedBase))
                    return typedBase;
            }
        }
        catch { }

        var slotEl = isOffered ? layout?.OfferedSlot : layout?.WantedSlot;
        var inputEl = isOffered ? layout?.OfferedCountInput : layout?.WantedCountInput;

        // 2) Check visible text inside the slot/label neighborhood matching known items from PlayerInventories
        var knownNames = BuildKnownInventoryItemNames();
        var anchorRect = default(RectangleF);
        bool hasAnchorRect = false;

        try
        {
            if (slotEl != null) { anchorRect = slotEl.GetClientRectCache; hasAnchorRect = anchorRect.Width > 0; }
            else if (inputEl != null) { anchorRect = inputEl.GetClientRectCache; hasAnchorRect = anchorRect.Width > 0; }
        }
        catch { }

        if (hasAnchorRect && knownNames.Count > 0)
        {
            string matchedInUi = null;
            CeWalkVisibleTree(panel, 7, el =>
            {
                var t = CeCleanUiText(CeGetElementText(el));
                if (string.IsNullOrWhiteSpace(t)) return false;
                if (!knownNames.Contains(t)) return false;

                try
                {
                    var r = el.GetClientRectCache;
                    if (Math.Abs(r.Center.X - anchorRect.Center.X) < 160f &&
                        Math.Abs(r.Center.Y - anchorRect.Center.Y) < 160f)
                    {
                        matchedInUi = t;
                        return true;
                    }
                }
                catch { }
                return false;
            });

            if (!string.IsNullOrWhiteSpace(matchedInUi))
                return matchedInUi;
        }

        // 3) Check direct text children on the slot element itself
        if (slotEl != null)
        {
            string directSlotName = null;
            CeWalkVisibleTree(slotEl, 3, el =>
            {
                var t = CeCleanUiText(CeGetElementText(el));
                if (IsPlausibleExchangeItemName(t))
                {
                    directSlotName = t;
                    return true;
                }
                return false;
            });

            if (!string.IsNullOrWhiteSpace(directSlotName))
                return directSlotName;
        }

        // 4) Universal fallback: briefly hover the slot element and read the item name from its tooltip
        if (slotEl != null)
        {
            var fromTooltip = await ReadItemBaseNameFromSlotHoverAsync(slotEl);
            if (!string.IsNullOrWhiteSpace(fromTooltip))
                return fromTooltip;
        }

        return null;
    }

    private HashSet<string> BuildKnownInventoryItemNames()
    {
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            var inventories = GameController?.IngameState?.ServerData?.PlayerInventories;
            if (inventories == null) return names;

            foreach (var playerInventory in inventories)
            {
                var items = playerInventory?.Inventory?.Items;
                if (items == null) continue;

                foreach (var item in items)
                {
                    if (item == null) continue;
                    var baseType = GameController.Files?.BaseItemTypes?.Translate(item.Metadata);
                    if (!string.IsNullOrWhiteSpace(baseType?.BaseName))
                        names.Add(baseType.BaseName);
                }
            }
        }
        catch { }

        return names;
    }

    private async Task<string> ReadItemBaseNameFromSlotHoverAsync(Element slotEl)
    {
        try
        {
            var slotRect = slotEl.GetClientRectCache;
            if (slotRect.Width <= 0 || slotRect.Height <= 0) return null;

            var windowOffset = GameController.Window.GetWindowRectangleTimeCache.TopLeft;
            var hoverPos = new Vector2(slotRect.Center.X + windowOffset.X, slotRect.Center.Y + windowOffset.Y);
            System.Windows.Forms.Cursor.Position = new System.Drawing.Point((int)hoverPos.X, (int)hoverPos.Y);

            Element tooltip = null;
            for (int retry = 0; retry < 6; retry++)
            {
                await Task.Delay(35);
                tooltip = ResolveActiveTooltip(slotEl);
                if (tooltip != null && CeSafeIsVisible(tooltip))
                    break;
            }

            if (tooltip == null || !CeSafeIsVisible(tooltip))
                return null;

            string candidateName = null;
            CeWalkVisibleTree(tooltip, 5, el =>
            {
                var t = CeCleanUiText(CeGetElementText(el));
                if (IsPlausibleExchangeItemName(t))
                {
                    candidateName = t;
                    return true;
                }
                return false;
            });

            return candidateName;
        }
        catch
        {
            return null;
        }
    }

    private static bool IsPlausibleExchangeItemName(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return false;
        var t = text.Trim();
        if (t.Length < 3 || t.Length > 60) return false;
        if (t.Equals("I Want", StringComparison.OrdinalIgnoreCase) ||
            t.Equals("I Have", StringComparison.OrdinalIgnoreCase) ||
            t.Equals("Select", StringComparison.OrdinalIgnoreCase) ||
            t.Equals("Select Currency", StringComparison.OrdinalIgnoreCase) ||
            t.Equals("Nothing Selected", StringComparison.OrdinalIgnoreCase) ||
            t.Equals("Place Order", StringComparison.OrdinalIgnoreCase) ||
            t.IndexOf("Market Ratio", StringComparison.OrdinalIgnoreCase) >= 0 ||
            t.IndexOf("Click to", StringComparison.OrdinalIgnoreCase) >= 0 ||
            t.IndexOf("Hold Alt", StringComparison.OrdinalIgnoreCase) >= 0 ||
            t.IndexOf("Right Click", StringComparison.OrdinalIgnoreCase) >= 0)
            return false;

        int letters = 0;
        foreach (var c in t)
        {
            if (char.IsLetter(c)) letters++;
        }

        if (letters < 3) return false;
        if (t.Contains(':')) return false;
        return true;
    }

    /// <summary>
    /// Get the best maker order ratio from the currency exchange market tooltip
    /// </summary>
    private async Task<float?> GetBestMakerOrderRatio(Element panel, CeUiLayout layout)
    {
        bool altHeld = false;
        try
        {
            LogMessage("🔍 Scanning market for maker orders...");

            var marketRatioElement = layout?.MarketRatioElement ?? FindCeMarketRatioElement(panel);
            if (marketRatioElement == null)
            {
                LogMessage("⚠️ Market Ratio element not found");
                return null;
            }

            string takerRatioText = ExtractRatioTextNearMarketRatio(marketRatioElement);
            LogMessage($"📊 Found Market Ratio element: {takerRatioText}");

            var marketRatioRect = marketRatioElement.GetClientRectCache;
            var windowOffset = GameController.Window.GetWindowRectangleTimeCache.TopLeft;
            var center = marketRatioRect.Center;
            var hoverPos = new Vector2(center.X + windowOffset.X, center.Y + windowOffset.Y);

            LogMessage($"🖱️ Hovering over Market Ratio at ({hoverPos.X:F0}, {hoverPos.Y:F0})");
            System.Windows.Forms.Cursor.Position = new System.Drawing.Point((int)hoverPos.X, (int)hoverPos.Y);
            await Task.Delay(60);

            LogMessage("⌨️ Holding Alt key...");
            keybd_event(VK_ALT, 0, 0, UIntPtr.Zero);
            altHeld = true;
            await Task.Delay(150);

            Element tooltip = null;
            for (int retry = 0; retry < 6; retry++)
            {
                tooltip = ResolveActiveTooltip(marketRatioElement);
                if (tooltip != null && CeSafeIsVisible(tooltip))
                {
                    LogMessage($"✅ Tooltip visible on attempt {retry + 1}");
                    break;
                }
                await Task.Delay(50);
            }

            if (tooltip == null || !CeSafeIsVisible(tooltip))
            {
                LogMessage("⚠️ Tooltip not visible after multiple attempts - cannot get maker orders");
                return null;
            }

            if (string.IsNullOrWhiteSpace(takerRatioText) || ParseRatioFromText(takerRatioText) == null)
                takerRatioText = ExtractRatioTextNearMarketRatio(marketRatioElement);

            LogMessage($"📝 Raw taker ratio text: '{takerRatioText}'");
            var takerRatio = ParseRatioFromText(takerRatioText);
            if (takerRatio == null || !takerRatio.HasValue)
            {
                LogMessage("⚠️ Could not parse taker ratio from Market Ratio text");
                return null;
            }

            LogMessage($"📊 Current taker ratio: {takerRatio.Value.want}:{takerRatio.Value.have} (we give {takerRatio.Value.have} to get {takerRatio.Value.want})");

            var makerOrders = new List<(float want, float have, float ratio)>();
            ScanTooltipForMakerOrders(tooltip, makerOrders, 0);

            if (makerOrders.Count == 0)
            {
                LogMessage("⚠️ No maker orders found in tooltip - falling back to taker ratio");
                return takerRatio.Value.have / takerRatio.Value.want;
            }

            var sortedOrders = makerOrders.OrderByDescending(o => o.ratio).ToList();
            LogMessage($"📊 Found {sortedOrders.Count} maker orders:");
            for (int i = 0; i < Math.Min(10, sortedOrders.Count); i++)
            {
                var order = sortedOrders[i];
                LogMessage($"  {i + 1}. {order.want:F2}:{order.have:F2} (ratio: {order.ratio:F4})");
            }

            float takerRatioValue = takerRatio.Value.have / takerRatio.Value.want;
            LogMessage($"🎯 Taker ratio value: {takerRatioValue:F4}, looking for highest maker below this");

            var bestMakerOrder = sortedOrders.FirstOrDefault(o => o.ratio < takerRatioValue);
            if (bestMakerOrder == default)
            {
                bestMakerOrder = sortedOrders.First();
                LogMessage($"⚠️ No maker order better than taker ({takerRatioValue:F4}), using highest: {bestMakerOrder.want:F2}:{bestMakerOrder.have:F2}");
            }
            else
            {
                LogMessage($"✅ Best maker order (top of book): {bestMakerOrder.want:F2}:{bestMakerOrder.have:F2} (ratio: {bestMakerOrder.ratio:F4})");
            }

            return bestMakerOrder.ratio;
        }
        catch (Exception ex)
        {
            LogError($"❌ Error scanning maker orders: {ex.Message}");
            LogError($"StackTrace: {ex.StackTrace}");
            return null;
        }
        finally
        {
            if (altHeld)
            {
                try { keybd_event(VK_ALT, 0, KEYEVENTF_KEYUP, UIntPtr.Zero); } catch { }
            }
        }
    }

    private Element ResolveActiveTooltip(Element target)
    {
        try
        {
            var t1 = target?.Tooltip;
            if (t1 != null && CeSafeIsVisible(t1) && (t1.ChildCount > 0 || !string.IsNullOrEmpty(CeGetElementText(t1))))
                return t1;
        }
        catch { }

        try
        {
            var t2 = target?.Parent?.Tooltip;
            if (t2 != null && CeSafeIsVisible(t2) && (t2.ChildCount > 0 || !string.IsNullOrEmpty(CeGetElementText(t2))))
                return t2;
        }
        catch { }

        try
        {
            var t3 = GameController?.IngameState?.UIHoverTooltip;
            if (t3 != null && CeSafeIsVisible(t3) && (t3.ChildCount > 0 || !string.IsNullOrEmpty(CeGetElementText(t3))))
                return t3;
        }
        catch { }

        try
        {
            var t4 = GameController?.IngameState?.UIHover?.Tooltip;
            if (t4 != null && CeSafeIsVisible(t4) && (t4.ChildCount > 0 || !string.IsNullOrEmpty(CeGetElementText(t4))))
                return t4;
        }
        catch { }

        return null;
    }

    private static string ExtractRatioTextNearMarketRatio(Element marketRatioElement)
    {
        var text = CeGetElementText(marketRatioElement) ?? "";
        if (text.Contains(':')) return text;

        try
        {
            var parts = new List<string>();
            if (!string.IsNullOrWhiteSpace(text)) parts.Add(text);

            var searchRoot = marketRatioElement.Parent ?? marketRatioElement;
            CeWalkVisibleTree(searchRoot, 3, el =>
            {
                var ct = CeGetElementText(el);
                if (!string.IsNullOrWhiteSpace(ct))
                    parts.Add(ct);
                return false;
            });

            foreach (var p in parts)
            {
                if (Regex.IsMatch(p, @"[\d.]+\s*:\s*[\d.]+"))
                    return p;
            }
        }
        catch { }

        return text;
    }

    /// <summary>
    /// Recursively scan tooltip element for maker orders
    /// </summary>
    private void ScanTooltipForMakerOrders(Element element, List<(float want, float have, float ratio)> makerOrders, int depth)
    {
        try
        {
            if (element == null || depth > 6) return;

            try
            {
                var text = CeGetElementText(element) ?? "";
                if (!string.IsNullOrEmpty(text))
                {
                    var parsedRatio = ParseRatioFromText(text);
                    if (parsedRatio is (float want, float have))
                    {
                        float ratioValue = have / want;
                        makerOrders.Add((want, have, ratioValue));

                        if (Settings.LiveSearch.General.DebugMode.Value)
                            LogMessage($"🔍 Found maker order: {want:F2}:{have:F2} (ratio: {ratioValue:F4})");
                    }
                }
            }
            catch (Exception ex)
            {
                if (Settings.LiveSearch.General.DebugMode.Value)
                    LogMessage($"⚠️ Error parsing element text at depth {depth}: {ex.Message}");
            }

            try
            {
                var children = element.Children;
                if (children != null)
                {
                    foreach (var child in children)
                    {
                        ScanTooltipForMakerOrders(child, makerOrders, depth + 1);
                    }
                }
            }
            catch { }
        }
        catch (Exception ex)
        {
            if (Settings.LiveSearch.General.DebugMode.Value)
                LogMessage($"⚠️ Error scanning element at depth {depth}: {ex.Message}");
        }
    }

    /// <summary>
    /// Parse ratio from text like "{1} : {50}" or "1:50" or "{&lt; 1} : {1110.26}"
    /// </summary>
    private (float want, float have)? ParseRatioFromText(string text)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(text)) return null;

            var originalText = text;
            text = Regex.Replace(text, @"<<[^>]+>>", "");
            text = Regex.Replace(text, @"<[a-z]+>", "", RegexOptions.IgnoreCase);
            text = Regex.Replace(text, @"\{|\}", "");
            text = text.Replace("< ", "").Replace("> ", "");
            text = Regex.Replace(text, @"Market\s*Ratio\s*:?", "", RegexOptions.IgnoreCase).Trim();

            if (Settings.LiveSearch.General.DebugMode.Value)
                LogMessage($"📝 After cleanup: '{text}' (from '{originalText}')");

            var match = Regex.Match(text, @"([\d.]+)\s*:\s*([\d.]+)");
            if (match.Success)
            {
                if (float.TryParse(match.Groups[1].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out float want) &&
                    float.TryParse(match.Groups[2].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out float have))
                {
                    if (want > 0 && have > 0)
                    {
                        if (Settings.LiveSearch.General.DebugMode.Value)
                            LogMessage($"🔍 Parsed ratio from text: {want:F2}:{have:F2}");
                        return (want, have);
                    }
                }
            }

            if (text.Contains(':') && Settings.LiveSearch.General.DebugMode.Value)
                LogMessage($"⚠️ Could not parse ratio from: '{text}'");

            return null;
        }
        catch (Exception ex)
        {
            if (Settings.LiveSearch.General.DebugMode.Value)
                LogError($"❌ Error parsing ratio: {ex.Message}");
            return null;
        }
    }

    private int GetTotalItemAmount(BaseItemType offeredItemType) =>
        GetTotalItemAmount(offeredItemType?.BaseName);

    /// <summary>
    /// Get total amount of item in inventory/stash
    /// </summary>
    private int GetTotalItemAmount(string targetBaseName)
    {
        if (string.IsNullOrWhiteSpace(targetBaseName)) return 0;

        try
        {
            int amount = 0;
            var processedInventories = new HashSet<string>();

            LogDebug($"🔍 Scanning inventories for: {targetBaseName}");

            foreach (var playerInventory in GameController.IngameState.ServerData.PlayerInventories)
            {
                var inventory = playerInventory?.Inventory;
                if (inventory?.Items == null) continue;

                var inventoryKey = $"{inventory.InventType}_{inventory.Address}";
                if (!processedInventories.Add(inventoryKey)) continue;

                var inventoryTypeString = inventory.InventType.ToString();
                LogDebug($"  Checking inventory type: {inventoryTypeString}");

                foreach (var item in inventory.Items)
                {
                    if (item == null) continue;

                    var baseItemType = GameController.Files.BaseItemTypes.Translate(item.Metadata);
                    if (string.Equals(baseItemType?.BaseName, targetBaseName, StringComparison.OrdinalIgnoreCase))
                    {
                        var stack = item.GetComponent<ExileCore.PoEMemory.Components.Stack>();
                        int itemAmount = stack?.Size ?? 1;
                        amount += itemAmount;
                        LogDebug($"  Found {itemAmount}x {targetBaseName} in {inventoryTypeString}");
                    }
                }
            }

            return amount;
        }
        catch (Exception ex)
        {
            LogError($"Error counting items: {ex.Message}");
            return 0;
        }
    }

    /// <summary>
    /// Fill the offered amount input field
    /// </summary>
    private async Task FillOfferedAmountField(Element offeredItemCountInput, int amount)
    {
        if (!CanSendInput("fill in the offered amount")) return;

        try
        {
            if (offeredItemCountInput == null) return;

            LogMessage($"⌨️ Filling offered amount: {amount}");

            var inputRect = offeredItemCountInput.GetClientRectCache;
            var windowOffset = GameController.Window.GetWindowRectangleTimeCache.TopLeft;
            var center = inputRect.Center;
            var clickPos = new Vector2(center.X + windowOffset.X, center.Y + windowOffset.Y);

            System.Windows.Forms.Cursor.Position = new System.Drawing.Point((int)clickPos.X, (int)clickPos.Y);
            await Task.Delay(ActionDelayWithJitterMs);

            mouse_event(MOUSEEVENTF_LEFTDOWN, 0, 0, 0, UIntPtr.Zero);
            await Task.Delay(10);
            mouse_event(MOUSEEVENTF_LEFTUP, 0, 0, 0, UIntPtr.Zero);
            await Task.Delay(50);

            System.Windows.Forms.SendKeys.SendWait("^a");
            await Task.Delay(15);
            for (int i = 0; i < 6; i++)
            {
                System.Windows.Forms.SendKeys.SendWait("{BACKSPACE}");
                await Task.Delay(10);
            }

            System.Windows.Forms.SendKeys.SendWait(amount.ToString(CultureInfo.InvariantCulture));
            await Task.Delay(Settings.ActionDelay.Value);

            LogMessage($"✅ Filled offered amount: {amount}");
        }
        catch (Exception ex)
        {
            LogError($"Error filling offered amount: {ex.Message}");
        }
    }

    /// <summary>
    /// Fill the wanted amount input field
    /// </summary>
    private async Task FillWantedAmountField(Element wantedItemCountInput, int amount)
    {
        if (!CanSendInput("fill in the wanted amount")) return;

        try
        {
            if (wantedItemCountInput == null) return;

            LogMessage($"⌨️ Filling wanted amount: {amount}");

            var inputRect = wantedItemCountInput.GetClientRectCache;
            var windowOffset = GameController.Window.GetWindowRectangleTimeCache.TopLeft;
            var center = inputRect.Center;
            var clickPos = new Vector2(center.X + windowOffset.X, center.Y + windowOffset.Y);

            System.Windows.Forms.Cursor.Position = new System.Drawing.Point((int)clickPos.X, (int)clickPos.Y);
            await Task.Delay(ActionDelayWithJitterMs);

            mouse_event(MOUSEEVENTF_LEFTDOWN, 0, 0, 0, UIntPtr.Zero);
            await Task.Delay(10);
            mouse_event(MOUSEEVENTF_LEFTUP, 0, 0, 0, UIntPtr.Zero);
            await Task.Delay(50);

            System.Windows.Forms.SendKeys.SendWait("^a");
            await Task.Delay(15);
            for (int i = 0; i < 6; i++)
            {
                System.Windows.Forms.SendKeys.SendWait("{BACKSPACE}");
                await Task.Delay(10);
            }

            // Click slightly outside and back to clear any auto-filled highlight
            var clickPosRight = new Vector2(center.X + windowOffset.X + inputRect.Width / 2f + 5f, center.Y + windowOffset.Y);
            System.Windows.Forms.Cursor.Position = new System.Drawing.Point((int)clickPosRight.X, (int)clickPosRight.Y);
            await Task.Delay(20);
            mouse_event(MOUSEEVENTF_LEFTDOWN, 0, 0, 0, UIntPtr.Zero);
            await Task.Delay(10);
            mouse_event(MOUSEEVENTF_LEFTUP, 0, 0, 0, UIntPtr.Zero);
            await Task.Delay(20);

            System.Windows.Forms.Cursor.Position = new System.Drawing.Point((int)clickPos.X, (int)clickPos.Y);
            await Task.Delay(20);
            mouse_event(MOUSEEVENTF_LEFTDOWN, 0, 0, 0, UIntPtr.Zero);
            await Task.Delay(10);
            mouse_event(MOUSEEVENTF_LEFTUP, 0, 0, 0, UIntPtr.Zero);
            await Task.Delay(50);

            System.Windows.Forms.SendKeys.SendWait("^a");
            await Task.Delay(15);
            System.Windows.Forms.SendKeys.SendWait(amount.ToString(CultureInfo.InvariantCulture));
            await Task.Delay(Settings.ActionDelay.Value);

            LogMessage($"✅ Filled wanted amount: {amount}");
        }
        catch (Exception ex)
        {
            LogError($"Error filling wanted amount: {ex.Message}");
        }
    }

    /// <summary>
    /// Move cursor to the Place Order button
    /// </summary>
    private async Task ClickPlaceOrderButton(Element placeOrderButton)
    {
        try
        {
            LogMessage("🔘 Looking for Place Order button...");
            if (placeOrderButton == null)
            {
                LogMessage("⚠️ Place Order button not found");
                return;
            }

            var buttonRect = placeOrderButton.GetClientRectCache;
            var windowOffset = GameController.Window.GetWindowRectangleTimeCache.TopLeft;
            var buttonCenter = buttonRect.Center;
            var clickPos = new Vector2(buttonCenter.X + windowOffset.X, buttonCenter.Y + windowOffset.Y);

            LogMessage($"🖱️ Moving cursor to Place Order button at ({clickPos.X}, {clickPos.Y})");
            System.Windows.Forms.Cursor.Position = new System.Drawing.Point((int)clickPos.X, (int)clickPos.Y);
            await Task.Delay(ActionDelayWithJitterMs);

            LogMessage("✅ Moved mouse to Place Order button (ready to click)");
            LogMessage("💡 Click manually to confirm the order");
        }
        catch (Exception ex)
        {
            LogError($"Error moving cursor to place order: {ex.Message}");
        }
    }

    private Element FindCePlaceOrderButton(Element panel)
    {
        if (panel == null) return null;

        try
        {
            var fast = NavigateLowerPriceChildren(panel, ExchangePlaceOrderIndex, 0);
            var fastText = CeGetElementText(fast);
            if (fast != null && CeSafeIsVisible(fast) &&
                !string.IsNullOrEmpty(fastText) &&
                fastText.IndexOf("place order", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                return fast;
            }
        }
        catch { }

        Element found = null;
        CeWalkVisibleTree(panel, 5, el =>
        {
            var t = CeGetElementText(el)?.Trim();
            if (!string.IsNullOrEmpty(t) &&
                t.IndexOf("place order", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                try
                {
                    var r = el.GetClientRectCache;
                    if (r.Width > 30 && r.Height > 15)
                    {
                        found = el;
                        return true;
                    }
                }
                catch { }
            }
            return false;
        });

        return found;
    }

    private Element FindCeMarketRatioElement(Element panel)
    {
        if (panel == null) return null;

        Element best = null;
        CeWalkVisibleTree(panel, 6, el =>
        {
            var t = CeGetElementText(el);
            if (!string.IsNullOrEmpty(t) &&
                t.IndexOf("Market Ratio", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                try
                {
                    var r = el.GetClientRectCache;
                    if (r.Width > 20 && r.Height > 10)
                    {
                        best = el;
                        if (t.Contains(':'))
                            return true;
                    }
                }
                catch { }
            }
            return false;
        });

        return best;
    }

    /// <summary>
    /// Check if currency selector popup (I Have / I Want) is currently open over the exchange panel
    /// </summary>
    private bool IsCurrencyExchangeSelectorVisible(Element panel)
    {
        if (panel == null) return false;

        try
        {
            RectangleF panelRect;
            try { panelRect = panel.GetClientRectCache; }
            catch { return false; }

            var children = panel.Children;
            if (children == null) return false;

            foreach (var child in children)
            {
                if (child == null || !CeSafeIsVisible(child)) continue;

                bool childHasPlaceOrder = false;
                bool childHasMarketRatio = false;
                bool childHasWant = false;
                bool childHasHave = false;
                bool childHasPickerKeywords = false;

                CeWalkVisibleTree(child, 4, el =>
                {
                    var t = CeGetElementText(el)?.Trim();
                    if (string.IsNullOrEmpty(t)) return false;

                    if (t.IndexOf("place order", StringComparison.OrdinalIgnoreCase) >= 0)
                        childHasPlaceOrder = true;
                    else if (t.IndexOf("market ratio", StringComparison.OrdinalIgnoreCase) >= 0)
                        childHasMarketRatio = true;
                    else if (t.Equals("I Want", StringComparison.OrdinalIgnoreCase))
                        childHasWant = true;
                    else if (t.Equals("I Have", StringComparison.OrdinalIgnoreCase))
                        childHasHave = true;
                    else if (t.Equals("Popular", StringComparison.OrdinalIgnoreCase) ||
                             t.Equals("Divination Cards", StringComparison.OrdinalIgnoreCase) ||
                             t.Equals("Select Currency", StringComparison.OrdinalIgnoreCase))
                        childHasPickerKeywords = true;

                    return false;
                });

                if (childHasPlaceOrder || childHasMarketRatio)
                    continue;

                if (childHasPickerKeywords)
                    return true;

                if (childHasWant ^ childHasHave)
                {
                    try
                    {
                        var cr = child.GetClientRectCache;
                        if (cr.Width > panelRect.Width * 0.35f && cr.Height > panelRect.Height * 0.35f)
                            return true;
                    }
                    catch { }
                }
            }

            return false;
        }
        catch
        {
            return false;
        }
    }

    private static string CeGetElementText(Element el)
    {
        if (el == null) return null;
        try
        {
            var t = el.TextNoTags;
            if (!string.IsNullOrEmpty(t)) return t;
        }
        catch { }

        try { return el.Text; }
        catch { return null; }
    }

    private static string CeCleanUiText(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        var cleaned = Regex.Replace(text, @"<<[^>]+>>", "");
        cleaned = Regex.Replace(cleaned, @"</?[a-z][^>]*>", "", RegexOptions.IgnoreCase);
        return cleaned.Trim();
    }

    private static bool CeSafeIsVisible(Element el)
    {
        if (el == null) return false;
        try { return el.IsVisibleLocal; }
        catch { return false; }
    }

    private static void CeWalkVisibleTree(Element root, int maxDepth, Func<Element, bool> visitor) =>
        CeWalkVisibleTree(root, maxDepth, (el, _) => visitor(el));

    private static void CeWalkVisibleTree(Element root, int maxDepth, Func<Element, int, bool> visitor)
    {
        if (root == null) return;
        var stack = new Stack<(Element el, int depth)>();
        stack.Push((root, 0));

        while (stack.Count > 0)
        {
            var (el, depth) = stack.Pop();
            if (el == null || !CeSafeIsVisible(el)) continue;

            if (visitor(el, depth))
                return;

            if (depth >= maxDepth) continue;

            try
            {
                var children = el.Children;
                if (children == null) continue;
                for (int i = children.Count - 1; i >= 0; i--)
                {
                    var child = children[i];
                    if (child != null)
                        stack.Push((child, depth + 1));
                }
            }
            catch { }
        }
    }

    /// <summary>
    /// Check if button is pressed (same logic as POE2 version)
    /// </summary>
    private bool IsCurrencyExchangeButtonPressed(RectangleF buttonRect)
    {
        try
        {
            var prevState = _currencyExchangeMouseStateForRect.GetValueOrDefault(buttonRect);
            var cursorPos = System.Windows.Forms.Cursor.Position;
            var windowOffset = GameController.Window.GetWindowRectangleTimeCache.TopLeft;
            var relativeCursorX = cursorPos.X - windowOffset.X;
            var relativeCursorY = cursorPos.Y - windowOffset.Y;

            var isHovered = relativeCursorX >= buttonRect.X &&
                           relativeCursorX <= buttonRect.X + buttonRect.Width &&
                           relativeCursorY >= buttonRect.Y &&
                           relativeCursorY <= buttonRect.Y + buttonRect.Height;
            if (!isHovered)
            {
                _currencyExchangeMouseStateForRect[buttonRect] = null;
                return false;
            }

            var isPressed = System.Windows.Forms.Control.MouseButtons == System.Windows.Forms.MouseButtons.Left;
            _currencyExchangeMouseStateForRect[buttonRect] = isPressed;

            return isPressed && prevState == false;
        }
        catch (Exception ex)
        {
            LogError($"Error checking button press: {ex.Message}");
            return false;
        }
    }
}

using System;
using cAlgo.API;
using cAlgo.API.Internals;

namespace cAlgo.Robots
{
    // USD/JPY Tokyo Range Breakout - candle-close entry
    // Rules: Tokyo range bodies 00:00-05:40 Zurich, skip if range > 0.5 x daily ATR(14),
    // first M5 close outside the range = entry, max 1 buy + 1 sell per day,
    // stop = opposite range edge, no target, close all 19:00 Zurich.
    // Fixed lot size. No new trades when the balance is below the minimum.
    [Robot(AccessRights = AccessRights.None, TimeZone = TimeZones.UTC, AddIndicators = false)]
    public class USDJPYTokyoFinal : Robot
    {
        [Parameter("Lot Size", DefaultValue = 0.02, MinValue = 0.01, Step = 0.01)]
        public double LotSize { get; set; }

        [Parameter("ATR Fraction Limit", DefaultValue = 0.5, MinValue = 0.1, MaxValue = 2.0)]
        public double AtrFraction { get; set; }

        [Parameter("Skip Tuesday", DefaultValue = false)]
        public bool SkipTuesday { get; set; }

        [Parameter("Max Stop Pips (0 = off)", DefaultValue = 46, MinValue = 0)]
        public double MaxStopPips { get; set; }

        [Parameter("No New Trades Below Balance (0 = off)", DefaultValue = 85, MinValue = 0)]
        public double MinBalance { get; set; }

        private const string Label = "TokyoFinal";
        private const int RangeEndMin = 340;   // 05:40 Zurich
        private const int ExitMin = 1140;      // 19:00 Zurich

        private Bars _m5;
        private Bars _d1;
        private double _rangeHigh, _rangeLow;
        private bool _rangeReady, _skipToday, _buyUsed, _sellUsed;
        private DateTime _day = DateTime.MinValue;

        protected override void OnStart()
        {
            if (!SymbolName.StartsWith("USDJPY"))
            {
                Print("This bot is for USDJPY only. Current symbol: {0}. Stopping.", SymbolName);
                Stop();
                return;
            }
            _m5 = MarketData.GetBars(TimeFrame.Minute5);
            _d1 = MarketData.GetBars(TimeFrame.Daily);
            _m5.BarClosed += OnM5Closed;
            Print("Started. Zurich time {0:yyyy-MM-dd HH:mm}, order size {1} units ({2} lots).",
                ToZurich(Server.TimeInUtc), OrderVolume(), LotSize);
        }

        // UTC to Zurich using the EU daylight saving rule: +2 h from the last Sunday of
        // March 01:00 UTC to the last Sunday of October 01:00 UTC, otherwise +1 h.
        private static DateTime ToZurich(DateTime utc)
        {
            DateTime start = LastSunday(utc.Year, 3).AddHours(1);
            DateTime end = LastSunday(utc.Year, 10).AddHours(1);
            return utc.AddHours(utc >= start && utc < end ? 2 : 1);
        }

        private static DateTime LastSunday(int year, int month)
        {
            var d = new DateTime(year, month, 31);
            return d.AddDays(-(int)d.DayOfWeek);
        }

        private static int Minutes(DateTime t)
        {
            return t.Hour * 60 + t.Minute;
        }

        // QuantityToVolumeInUnits takes LOTS: 0.02 lots = 2,000 units.
        private double OrderVolume()
        {
            return Symbol.NormalizeVolumeInUnits(Symbol.QuantityToVolumeInUnits(LotSize), RoundingMode.Down);
        }

        // Average true range of the last 14 completed daily bars.
        private double DailyAtr14()
        {
            int n = _d1.Count;                 // index n-1 is the current day
            if (n < 16) return double.NaN;
            double sum = 0;
            for (int i = n - 15; i <= n - 2; i++)
            {
                double prev = _d1.ClosePrices[i - 1];
                sum += Math.Max(_d1.HighPrices[i], prev) - Math.Min(_d1.LowPrices[i], prev);
            }
            return sum / 14.0;
        }

        private void BuildRange(DateTime day, int last)
        {
            double hi = double.MinValue, lo = double.MaxValue;
            int count = 0, firstAfter = last + 1;
            for (int i = last; i >= 0; i--)
            {
                DateTime z = ToZurich(_m5.OpenTimes[i]);
                if (z.Date != day) break;
                if (Minutes(z) >= RangeEndMin) { firstAfter = i; continue; }
                hi = Math.Max(hi, Math.Max(_m5.OpenPrices[i], _m5.ClosePrices[i]));
                lo = Math.Min(lo, Math.Min(_m5.OpenPrices[i], _m5.ClosePrices[i]));
                count++;
            }
            double atr = DailyAtr14();
            if (count < 58 || double.IsNaN(atr))   // 68 candles expected
            {
                _skipToday = true;
                Print("Skip day: not enough data ({0}/68 range candles).", count);
                return;
            }
            double width = hi - lo;
            if (width <= 0 || width > AtrFraction * atr)
            {
                _skipToday = true;
                Print("Skip day: range {0:F1} pips vs limit {1:F1} pips.",
                    width / Symbol.PipSize, AtrFraction * atr / Symbol.PipSize);
                return;
            }
            _rangeHigh = hi;
            _rangeLow = lo;
            _rangeReady = true;

            // After a restart: a side that already broke out today is not traded again or late.
            for (int i = firstAfter; i < last; i++)
            {
                if (_m5.ClosePrices[i] > hi) _buyUsed = true;
                if (_m5.ClosePrices[i] < lo) _sellUsed = true;
            }
            Print("Range ready: high {0:F3} low {1:F3} width {2:F1} pips. Buy used: {3}, sell used: {4}.",
                hi, lo, width / Symbol.PipSize, _buyUsed, _sellUsed);
        }

        private void CloseOpenTrades(DateTime zurich)
        {
            foreach (var pos in Positions.FindAll(Label, SymbolName))
            {
                bool oldTrade = ToZurich(pos.EntryTime).Date < zurich.Date;
                if (Minutes(zurich) < ExitMin && !oldTrade) continue;
                var r = ClosePosition(pos);
                if (r.IsSuccessful) Print("Time exit: {0} closed.", pos.TradeType);
                else Print("Time exit failed: {0}. Will retry on the next candle.", r.Error);
            }
        }

        private void OnM5Closed(BarClosedEventArgs args)
        {
            DateTime zurich = ToZurich(Server.TimeInUtc);
            if (zurich.Date != _day)
            {
                _day = zurich.Date;
                _rangeReady = _skipToday = _buyUsed = _sellUsed = false;
            }

            CloseOpenTrades(zurich);

            int mins = Minutes(zurich);
            if (mins < RangeEndMin || mins >= ExitMin || _skipToday) return;
            if (zurich.DayOfWeek == DayOfWeek.Saturday || zurich.DayOfWeek == DayOfWeek.Sunday) return;
            if (SkipTuesday && zurich.DayOfWeek == DayOfWeek.Tuesday) return;

            // In BarClosed the last bar in the collection is the candle that just closed.
            int last = _m5.Count - 1;
            if (!_rangeReady) BuildRange(zurich.Date, last);
            if (!_rangeReady) return;

            double close = _m5.ClosePrices[last];
            if (!_buyUsed && close > _rangeHigh)
            {
                _buyUsed = true;
                Enter(TradeType.Buy, close, _rangeLow);
            }
            else if (!_sellUsed && close < _rangeLow)
            {
                _sellUsed = true;
                Enter(TradeType.Sell, close, _rangeHigh);
            }
        }

        private void Enter(TradeType side, double close, double stopPrice)
        {
            if (MinBalance > 0 && Account.Balance < MinBalance)
            {
                Print("{0} skipped: balance {1:F2} is below {2:F2}.", side, Account.Balance, MinBalance);
                return;
            }
            // Stop distance is measured from the entry price: Ask for a buy, Bid for a sell.
            double distance = side == TradeType.Buy ? Symbol.Ask - stopPrice : stopPrice - Symbol.Bid;
            double stopPips = Math.Round(distance / Symbol.PipSize, 1);
            if (stopPips <= 0)
            {
                Print("{0} skipped: price is already past the stop.", side);
                return;
            }
            if (MaxStopPips > 0 && stopPips > MaxStopPips)
            {
                Print("{0} skipped: stop {1:F1} pips is over the {2:F1} pip limit.", side, stopPips, MaxStopPips);
                return;
            }
            var r = ExecuteMarketOrder(side, SymbolName, OrderVolume(), Label, stopPips, null);
            if (r.IsSuccessful)
                Print("{0} opened at {1:F3} (candle close {2:F3}), stop {3:F3}, {4:F1} pips.",
                    side, r.Position.EntryPrice, close, stopPrice, stopPips);
            else
                Print("{0} order FAILED: {1}", side, r.Error);
        }

        protected override void OnStop()
        {
            if (_m5 != null) _m5.BarClosed -= OnM5Closed;
        }
    }
}

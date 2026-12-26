// DeltaProfileFeed.cs — NinjaTrader 8 indicator
// Records traded volume at every price in every bar, split into buys (traded at the ask) and sells (traded at the bid),
// for the "Delta Volume Profile" drawing tool. Add it once to the chart, with Tick Replay turned on in the chart's
// Data Series settings, so the history is rebuilt tick by tick. It draws nothing itself.
//
// Install: copy to Documents\NinjaTrader 8\bin\Custom\Indicators\ and compile (F5) in the NinjaScript Editor.

#region Using declarations
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.ComponentModel.DataAnnotations;
using System.Xml.Serialization;
using NinjaTrader.Cbi;
using NinjaTrader.Data;
using NinjaTrader.Gui;
using NinjaTrader.NinjaScript;
#endregion

namespace NinjaTrader.NinjaScript.Indicators
{
	public class DeltaProfileFeed : Indicator
	{
		// Volume at each price of one bar, from Base (a price in ticks) upwards
		private class BarFootprint
		{
			public int Base;
			public int[] Buy;
			public int[] Sell;
		}

		private struct PendingTrade
		{
			public int Key;
			public int Volume;
			public bool IsBuy;
		}

		private readonly object sync = new object();
		private readonly List<BarFootprint> footprints = new List<BarFootprint>();
		// Per bar, in trade order: [0] net delta, [1] lowest and [2] highest running delta inside the bar, [3] volume.
		// Used by the Cumulative Delta Window drawing tool.
		private readonly List<long[]> paths = new List<long[]>();
		private readonly List<PendingTrade> pending = new List<PendingTrade>();
		private double lastPrice;
		private int version;
		private int lastBarWithData = -1;
		private bool warned;

		private static readonly object registryLock = new object();
		private static readonly List<WeakReference> registry = new List<WeakReference>();

		protected override void OnStateChange()
		{
			if (State == State.SetDefaults)
			{
				Description = "Records buy/sell volume at each price of each bar for the Delta Volume Profile drawing tool. Turn on Tick Replay for history.";
				Name = "DeltaProfileFeed";
				Calculate = Calculate.OnEachTick;   // needed so each trade lands in the bar it belongs to
				IsOverlay = true;
				DisplayInDataBox = false;
				DrawOnPricePanel = true;
				PaintPriceMarkers = false;
				IsSuspendedWhileInactive = false;
				BarsRequiredToPlot = 0;
			}
			else if (State == State.DataLoaded)
			{
				lock (sync)
				{
					footprints.Clear();
					paths.Clear();
					pending.Clear();
					version = 0;
					lastBarWithData = -1;
				}
				lock (registryLock)
				{
					registry.RemoveAll(w => !w.IsAlive);
					registry.Add(new WeakReference(this));
				}
				if (Bars != null && !Bars.IsTickReplay)
					Print("DeltaProfileFeed: Tick Replay is off for " + Instrument.FullName + ", so profiles will only cover bars formed while the chart is open. Turn on Tick Replay in the chart's Data Series settings.");
			}
			else if (State == State.Terminated)
			{
				lock (registryLock)
					registry.RemoveAll(w => !w.IsAlive || ReferenceEquals(w.Target, this));
			}
		}

		// Trades arrive here first. The bar a trade belongs to is only certain in the OnBarUpdate call that follows
		// (the trade that opens a new bar comes through before CurrentBar moves on), so hold it until then.
		protected override void OnMarketData(MarketDataEventArgs e)
		{
			if (e.MarketDataType != MarketDataType.Last || BarsInProgress != 0)
				return;

			bool isBuy;
			if (e.Ask > 0 && e.Price >= e.Ask) isBuy = true;
			else if (e.Bid > 0 && e.Price <= e.Bid) isBuy = false;
			else if (e.Bid > 0 && e.Ask > 0) isBuy = (e.Price - e.Bid) >= (e.Ask - e.Price);
			else isBuy = e.Price >= lastPrice;
			lastPrice = e.Price;

			PendingTrade t;
			t.Key = (int)Math.Round(e.Price / TickSize);
			t.Volume = (int)Math.Min(int.MaxValue, e.Volume);
			t.IsBuy = isBuy;
			lock (sync)
				pending.Add(t);
		}

		protected override void OnBarUpdate()
		{
			if (BarsInProgress != 0)
				return;
			if (!warned && Calculate != Calculate.OnEachTick)
			{
				warned = true;
				Print("DeltaProfileFeed: set 'Calculate' to 'On each tick', otherwise trades can land in the wrong bar.");
			}

			lock (sync)
			{
				if (pending.Count == 0)
					return;
				while (footprints.Count <= CurrentBar)
					footprints.Add(null);
				while (paths.Count <= CurrentBar)
					paths.Add(null);
				BarFootprint fp = footprints[CurrentBar];
				long[] path = paths[CurrentBar];
				if (path == null)
				{
					path = new long[4];
					paths[CurrentBar] = path;
				}
				foreach (PendingTrade t in pending)
				{
					if (fp == null)
					{
						fp = new BarFootprint { Base = t.Key - 64, Buy = new int[129], Sell = new int[129] };
						footprints[CurrentBar] = fp;
					}
					int i = t.Key - fp.Base;
					if (i < 0 || i >= fp.Buy.Length)
					{
						Grow(fp, t.Key);
						i = t.Key - fp.Base;
					}
					if (t.IsBuy) fp.Buy[i] += t.Volume;
					else fp.Sell[i] += t.Volume;
					path[0] += t.IsBuy ? t.Volume : -t.Volume;
					if (path[0] < path[1]) path[1] = path[0];
					if (path[0] > path[2]) path[2] = path[0];
					path[3] += t.Volume;
				}
				pending.Clear();
				lastBarWithData = CurrentBar;
				version++;
			}
		}

		private static void Grow(BarFootprint fp, int key)
		{
			int lo = Math.Min(fp.Base, key - 16);
			int hi = Math.Max(fp.Base + fp.Buy.Length - 1, key + 16);
			int[] buy = new int[hi - lo + 1];
			int[] sell = new int[hi - lo + 1];
			Array.Copy(fp.Buy, 0, buy, fp.Base - lo, fp.Buy.Length);
			Array.Copy(fp.Sell, 0, sell, fp.Base - lo, fp.Sell.Length);
			fp.Base = lo;
			fp.Buy = buy;
			fp.Sell = sell;
		}

		#region Used by the drawing tool

		// The feed recording the given chart bars (same Bars object, or failing that the same instrument and bar type).
		public static DeltaProfileFeed FindFor(Bars bars)
		{
			if (bars == null)
				return null;
			lock (registryLock)
			{
				registry.RemoveAll(w => !w.IsAlive);
				DeltaProfileFeed fallback = null;
				foreach (WeakReference w in registry)
				{
					DeltaProfileFeed f = w.Target as DeltaProfileFeed;
					if (f == null || f.State == State.Terminated || f.Bars == null)
						continue;
					if (ReferenceEquals(f.Bars, bars))
						return f;
					if (fallback == null && f.Bars.Instrument != null && bars.Instrument != null
						&& f.Bars.Instrument.FullName == bars.Instrument.FullName
						&& f.Bars.BarsPeriod.ToString() == bars.BarsPeriod.ToString())
						fallback = f;
				}
				return fallback;
			}
		}

		[Browsable(false)]
		[XmlIgnore]
		public int DataVersion { get { lock (sync) return version; } }

		[Browsable(false)]
		[XmlIgnore]
		public int LastBarWithData { get { lock (sync) return lastBarWithData; } }

		[Browsable(false)]
		[XmlIgnore]
		public bool TickReplayOn { get { return Bars != null && Bars.IsTickReplay; } }

		// Adds buy/sell volume per price (in ticks) for bars fromBar..toBar into the dictionary: value[0] = buys, value[1] = sells.
		// Returns how many of those bars had any recorded trades.
		public int Collect(int fromBar, int toBar, Dictionary<int, long[]> into)
		{
			int barsWithData = 0;
			lock (sync)
			{
				int a = Math.Max(0, fromBar), b = Math.Min(toBar, footprints.Count - 1);
				for (int i = a; i <= b; i++)
				{
					BarFootprint fp = footprints[i];
					if (fp == null)
						continue;
					barsWithData++;
					for (int j = 0; j < fp.Buy.Length; j++)
					{
						int bv = fp.Buy[j], sv = fp.Sell[j];
						if (bv == 0 && sv == 0)
							continue;
						long[] v;
						if (!into.TryGetValue(fp.Base + j, out v))
						{
							v = new long[2];
							into[fp.Base + j] = v;
						}
						v[0] += bv;
						v[1] += sv;
					}
				}
			}
			return barsWithData;
		}

		// Per-bar delta for bars fromBar..toBar, in order: each entry is null (no trades recorded) or
		// { net delta, lowest running delta inside the bar, highest running delta inside the bar, volume }.
		public List<long[]> CollectDeltaPath(int fromBar, int toBar)
		{
			List<long[]> list = new List<long[]>();
			lock (sync)
			{
				for (int i = Math.Max(0, fromBar); i <= toBar; i++)
				{
					long[] p = i < paths.Count ? paths[i] : null;
					list.Add(p == null ? null : new long[] { p[0], p[1], p[2], p[3] });
				}
			}
			return list;
		}

		#endregion
	}
}

#region NinjaScript generated code. Neither change nor remove.

namespace NinjaTrader.NinjaScript.Indicators
{
	public partial class Indicator : NinjaTrader.Gui.NinjaScript.IndicatorRenderBase
	{
		private DeltaProfileFeed[] cacheDeltaProfileFeed;
		public DeltaProfileFeed DeltaProfileFeed()
		{
			return DeltaProfileFeed(Input);
		}

		public DeltaProfileFeed DeltaProfileFeed(ISeries<double> input)
		{
			if (cacheDeltaProfileFeed != null)
				for (int idx = 0; idx < cacheDeltaProfileFeed.Length; idx++)
					if (cacheDeltaProfileFeed[idx] != null &&  cacheDeltaProfileFeed[idx].EqualsInput(input))
						return cacheDeltaProfileFeed[idx];
			return CacheIndicator<DeltaProfileFeed>(new DeltaProfileFeed(), input, ref cacheDeltaProfileFeed);
		}
	}
}

namespace NinjaTrader.NinjaScript.MarketAnalyzerColumns
{
	public partial class MarketAnalyzerColumn : MarketAnalyzerColumnBase
	{
		public Indicators.DeltaProfileFeed DeltaProfileFeed()
		{
			return indicator.DeltaProfileFeed(Input);
		}

		public Indicators.DeltaProfileFeed DeltaProfileFeed(ISeries<double> input )
		{
			return indicator.DeltaProfileFeed(input);
		}
	}
}

namespace NinjaTrader.NinjaScript.Strategies
{
	public partial class Strategy : NinjaTrader.Gui.NinjaScript.StrategyRenderBase
	{
		public Indicators.DeltaProfileFeed DeltaProfileFeed()
		{
			return indicator.DeltaProfileFeed(Input);
		}

		public Indicators.DeltaProfileFeed DeltaProfileFeed(ISeries<double> input )
		{
			return indicator.DeltaProfileFeed(input);
		}
	}
}

#endregion

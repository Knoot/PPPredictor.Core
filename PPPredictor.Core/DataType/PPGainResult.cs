using static PPPredictor.Core.DataType.Enums;

namespace PPPredictor.Core.DataType
{
    public enum PPGainStatus { Unavailable, Available, Cached }

    public class PPGainResult
    {
        internal static readonly PPGainResult Unknown = new PPGainResult();

        private readonly double _ppTotal;
        private readonly double _ppGainWeighted;
        private readonly double _ppGainRaw;
        private readonly double _ppDisplayValue;

        public double PpTotal { get => _ppTotal; }
        public double PpGainWeighted { get => _ppGainWeighted; }
        public double PpGainRaw { get => _ppGainRaw; }
        public double PpDisplayValue { get => _ppDisplayValue; }
        public PPGainStatus Status { get; }
        public bool HasGain => Status != PPGainStatus.Unavailable;

        public PPGainResult() : this(0, 0, 0, PPGainCalculationType.Raw, PPGainStatus.Unavailable) { }

        public PPGainResult(double ppTotal, double ppGainWeighted, double ppGainRaw, PPGainCalculationType pPGainCalculationType)
            : this(ppTotal, ppGainWeighted, ppGainRaw, pPGainCalculationType, PPGainStatus.Available) { }

        internal PPGainResult(double ppTotal, double ppGainWeighted, double ppGainRaw, PPGainCalculationType pPGainCalculationType, PPGainStatus status)
        {
            _ppTotal = ppTotal;
            _ppGainWeighted = ppGainWeighted;
            _ppGainRaw = ppGainRaw;
            Status = Finite(ppTotal) && Finite(ppGainWeighted) && Finite(ppGainRaw) ? status : PPGainStatus.Unavailable;
            switch (pPGainCalculationType)
            {
                case PPGainCalculationType.Weighted:
                    _ppDisplayValue = PpGainWeighted;
                    break;
                case PPGainCalculationType.Raw:
                    _ppDisplayValue = PpGainRaw;
                    break;
            }
        }

        internal static PPGainResult Unavailable(double ppTotal) =>
            new PPGainResult(ppTotal, 0, 0, PPGainCalculationType.Raw, PPGainStatus.Unavailable);

        private static bool Finite(double value) => !double.IsNaN(value) && !double.IsInfinity(value);

        public override string ToString()
        {
            return $"PPGainResult: PpTotal {PpTotal} PpGainWeighted {PpGainWeighted} PpGainRaw {PpGainRaw} GetDisplayPPValue {PpDisplayValue}";
        }
    }
}

namespace PPPredictor.Core.DataType
{
    public class PPPBeatMapInfo
    {
        PPPStarRating _baseStarRating = new PPPStarRating();
        PPPStarRating _modifiedStarRating = new PPPStarRating();
        BeatSaberEncapsulation.BeatmapKey _beatmapkey;
        string _customLevelHash;
        double _maxPP = -1;
        internal Curve.ScoreSaberV3Map V3Map { get; set; }
        internal bool V3NoPP { get; set; }
        string _selectedMapSearchString;
        bool _oldDotsEnabled;

        public PPPStarRating BaseStarRating { get => _baseStarRating; set => _baseStarRating = value; }
        internal PPPStarRating ModifiedStarRating { get => _modifiedStarRating; set => _modifiedStarRating = value; }
        public BeatSaberEncapsulation.BeatmapKey BeatmapKey { get => _beatmapkey; set => _beatmapkey = value; }
        public double MaxPP { get => _maxPP; set => _maxPP = value; }
        public Enums.PPCalculationBlockReason CalculationBlockReason { get; internal set; }
        public string SelectedMapSearchString { get => _selectedMapSearchString; set => _selectedMapSearchString = value; }
        public bool OldDotsEnabled { get => _oldDotsEnabled; set => _oldDotsEnabled = value; }
        public bool MapInfoRefreshFailed { get; internal set; }
        public string CustomLevelHash { get => _customLevelHash; set => _customLevelHash = value; }

        public PPPBeatMapInfo()
        {
            _baseStarRating = _modifiedStarRating = new PPPStarRating();
        }
        public PPPBeatMapInfo(PPPBeatMapInfo beatMapInfo, PPPStarRating baseStars) : this(beatMapInfo.CustomLevelHash, beatMapInfo.BeatmapKey)
        {
            _baseStarRating = _modifiedStarRating = baseStars;
        }
        public PPPBeatMapInfo(string customLevelHash, BeatSaberEncapsulation.BeatmapKey beatmapKey)
        {
            _customLevelHash = customLevelHash;
            this._beatmapkey = beatmapKey;
        }

        internal PPPBeatMapInfo Copy() => new PPPBeatMapInfo
        {
            CustomLevelHash = CustomLevelHash,
            BeatmapKey = BeatmapKey == null ? null : new BeatSaberEncapsulation.BeatmapKey
            {
                serializedName = BeatmapKey.serializedName,
                difficulty = BeatmapKey.difficulty
            },
            BaseStarRating = BaseStarRating?.Copy(),
            ModifiedStarRating = ModifiedStarRating?.Copy(),
            MaxPP = MaxPP,
            V3Map = V3Map,
            V3NoPP = V3NoPP,
            CalculationBlockReason = CalculationBlockReason,
            SelectedMapSearchString = SelectedMapSearchString,
            OldDotsEnabled = OldDotsEnabled,
            MapInfoRefreshFailed = MapInfoRefreshFailed
        };
    }
}

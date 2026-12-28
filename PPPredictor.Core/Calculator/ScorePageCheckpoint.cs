using System.Collections.Generic;

namespace PPPredictor.Core.Calculator
{
    internal sealed class ScorePageCheckpoint<TPage>
    {
        private readonly double profileTotal;
        private readonly long scoreRevision;
        private readonly long ratingRevision;

        internal List<TPage> Pages { get; } = new List<TPage>();
        internal TPage RecentHead { get; set; }

        internal ScorePageCheckpoint(ScoreSyncState owner, double profileTotal)
        {
            this.profileTotal = profileTotal;
            scoreRevision = owner.ScoreRevision;
            ratingRevision = owner.RatingRevision;
        }

        internal bool Matches(ScoreSyncState owner, double total) =>
            profileTotal == total
            && scoreRevision == owner.ScoreRevision && ratingRevision == owner.RatingRevision;
    }
}

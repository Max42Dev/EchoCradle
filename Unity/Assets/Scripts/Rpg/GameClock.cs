using System;

namespace EchoCradle.Rpg
{
    /// <summary>
    /// Turns real play time into game time. The length of a game day comes from
    /// <c>Assets/Data/World.json</c>; the time itself is <see cref="CampaignData.WorldMinutes"/>.
    /// </summary>
    public sealed class GameClock
    {
        public const int MinutesPerDay = 24 * 60;

        private readonly double _gameMinutesPerRealSecond;
        private double _elapsed;

        /// <summary>Game minutes played but not yet counted by the world: the fraction a smooth sky needs.</summary>
        public double Pending => _elapsed;

        public GameClock(double realMinutesPerDay)
        {
            if (!(realMinutesPerDay > 0)) throw new ArgumentOutOfRangeException(nameof(realMinutesPerDay), "A game day needs a length.");
            _gameMinutesPerRealSecond = MinutesPerDay / (realMinutesPerDay * 60);
        }

        /// <summary>A friend's game: the time is the host's, as it was told last.</summary>
        public void Follow(WorldRepository repo, double worldMinutes)
        {
            repo.Campaign.WorldMinutes = (long)worldMinutes;
            _elapsed = worldMinutes - (long)worldMinutes;
        }

        /// <summary>Counts play time and moves the world on by every full game minute.</summary>
        public void Tick(WorldRepository repo, float realSeconds)
        {
            _elapsed += realSeconds * _gameMinutesPerRealSecond;
            int minutes = (int)_elapsed;
            // While a save is being written the minutes wait for a later frame.
            if (minutes > 0 && repo.TryPassTime(minutes)) _elapsed -= minutes;
        }
    }
}

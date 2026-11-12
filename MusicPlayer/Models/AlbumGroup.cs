using System.Collections.Generic;
using System.Linq;

namespace MusicPlayer.Models
{
    /// <summary>
    /// A group of tracks sharing the same album tag, shown as a card in the
    /// album grid. <see cref="FirstTrack"/> is used for the cover thumbnail;
    /// because <see cref="Track"/> implements INotifyPropertyChanged, the
    /// thumbnail binding updates automatically once the art finishes loading.
    /// </summary>
    public sealed class AlbumGroup
    {
        public string Album { get; }
        public Track? FirstTrack { get; }
        public IReadOnlyList<Track> Tracks { get; }
        public int TrackCount => Tracks.Count;
        public string TrackCountText => Tracks.Count + " 首";

        public AlbumGroup(string album, IEnumerable<Track> tracks)
        {
            Album = string.IsNullOrWhiteSpace(album) ? "未知专辑" : album;
            var list = tracks.ToList();
            Tracks = list;
            FirstTrack = list.FirstOrDefault();
        }
    }
}

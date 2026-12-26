using System.Collections.Generic;

namespace LME.Uaflix.Models
{
    public sealed class UaflixApiSearchResponse
    {
        public List<UaflixApiSearchItem> items { get; set; }
        public string next_cursor { get; set; }
        public int? total { get; set; }
    }

    public sealed class UaflixApiSearchItem
    {
        public long id { get; set; }
        public string slug { get; set; }
        public string name { get; set; }
        public string name_ua { get; set; }
        public string name_original { get; set; }
        public int year { get; set; }
        public List<string> genres { get; set; }
        public string poster_url { get; set; }
        public double? imdb_rating { get; set; }
        public bool is_series { get; set; }
        public bool is_announcement { get; set; }
        public bool has_playback { get; set; }
        public string badge { get; set; }
    }

    public sealed class UaflixApiEpisodesResponse
    {
        public long? series_id { get; set; }
        public List<UaflixApiSeasonItem> seasons { get; set; }
    }

    public sealed class UaflixApiSeasonItem
    {
        public int? number { get; set; }
        public List<UaflixApiEpisodeItem> episodes { get; set; }
    }

    public sealed class UaflixApiEpisodeItem
    {
        public long? id { get; set; }
        public int? season { get; set; }
        public int? number { get; set; }
        public int? episode { get; set; }
        public string name { get; set; }
        public string title { get; set; }
        public string poster_url { get; set; }
        public string premiere { get; set; }
        public bool? has_playback { get; set; }
        public UaflixApiPlace place { get; set; }
    }

    public sealed class UaflixApiPlace
    {
        public int? season { get; set; }
        public int? episode { get; set; }
    }

    public sealed class UaflixApiPlaybackResponse
    {
        public string mode { get; set; }
        public string reason { get; set; }
        public UaflixApiStream stream { get; set; }
        public UaflixApiPage page { get; set; }
        public List<UaflixApiSubtitle> subtitles { get; set; }
        public string poster { get; set; }
    }

    public sealed class UaflixApiStream
    {
        public string url { get; set; }
        public string format { get; set; }
    }

    public sealed class UaflixApiPage
    {
        public string url { get; set; }
    }

    public sealed class UaflixApiSubtitle
    {
        public string url { get; set; }
        public string language { get; set; }
        public string lang { get; set; }
        public string label { get; set; }
        public string format { get; set; }
    }

    public sealed class UaflixDeviceStartResponse
    {
        public string device_code { get; set; }
        public string user_code { get; set; }
        public string code { get; set; }
        public string verification_uri { get; set; }
        public string verification_url { get; set; }
        public string verification_uri_complete { get; set; }
        public string verification_url_complete { get; set; }
        public int? expires_in { get; set; }
        public int? poll_interval_seconds { get; set; }
        public int? interval { get; set; }
    }

    public sealed class UaflixDevicePollResponse
    {
        public string status { get; set; }
        public string error { get; set; }
        public string access_token { get; set; }
        public string refresh_token { get; set; }
        public int? expires_in { get; set; }
        public int? poll_interval_seconds { get; set; }
    }

    public sealed class UaflixTokenResponse
    {
        public string access_token { get; set; }
        public string refresh_token { get; set; }
        public int? expires_in { get; set; }
        public string error { get; set; }
    }
}

namespace Jellyfin.Profiles.Models
{
    /// <summary>
    /// POST /me/pin (issue #50): a profile changes its own PIN, knowing the current one. There is
    /// no profile id, because the caller is the profile, and no way to clear a PIN: adding and
    /// removing one stay with the main account.
    /// </summary>
    public class ChangeOwnPinRequest
    {
        /// <summary>The PIN the profile has now.</summary>
        public string? CurrentPin { get; set; }

        /// <summary>The new PIN, 4 to 8 digits.</summary>
        public string? NewPin { get; set; }
    }
}

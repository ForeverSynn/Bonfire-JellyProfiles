using System;
using System.Linq;
using System.Threading.Tasks;
using Jellyfin.Profiles.Models;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;

namespace Jellyfin.Profiles.Controllers
{
    /// <summary>
    /// A profile's own name and picture (P2-713). A partial of <see cref="ProfilesController"/>,
    /// so tests/js/apidocs.js reads this route with the rest.
    /// <para>
    /// <c>update</c> is the main account's, with the main PIN, and rewrites the whole profile.
    /// This is the other way in: the person signed in as the profile changing how it looks, and
    /// nothing it may do. The caller is the profile by construction: the request has no profile
    /// id to point elsewhere and no field for a rating, PIN, library, limit, device or theme, so a
    /// body carrying one is read without it.
    /// </para>
    /// </summary>
    public partial class ProfilesController
    {
        /// <summary>
        /// Changes the signed-in profile's own name and picture. A main account is refused:
        /// its name is its username, and it has <c>update</c>.
        /// </summary>
        [HttpPost("me")]
        [ProducesResponseType(StatusCodes.Status200OK)]
        [ProducesResponseType(StatusCodes.Status400BadRequest)]
        [ProducesResponseType(StatusCodes.Status401Unauthorized)]
        [ProducesResponseType(StatusCodes.Status404NotFound)]
        public async Task<ActionResult> UpdateOwnProfile([FromBody] UpdateOwnProfileRequest request)
        {
            var config = Plugin.Instance?.Configuration;
            if (config == null) return BadRequest("Plugin configuration missing.");

            var callerId = GetCurrentUserId();
            if (callerId == null) return Unauthorized();
            if (request == null) return BadRequest("Missing request body.");

            // Exactly a sub-profile: a row of its own, under a main account that is not itself.
            var mapping = FindMapping(callerId.Value);
            if (mapping == null || mapping.MasterUserId == Guid.Empty || mapping.MasterUserId == callerId.Value)
                return Unauthorized("Only a profile can change its own name and picture.");

            var user = _userManager.GetUserById(callerId.Value);
            var mainUser = _userManager.GetUserById(mapping.MasterUserId);
            if (user == null || mainUser == null) return NotFound("Profile not found.");

            // Everything that can be refused is checked before anything is written, so a refusal leaves
            // the profile as it was (the picture used to be written first, ST-11).
            string? newName = null;
            string? newUsername = null;
            if (request.ProfileName != null)
            {
                // The main account's name only for a rename: one a profile already has stays
                // editable (see UpdateProfile).
                var renamed = !string.Equals(mapping.ProfileName?.Trim(), request.ProfileName.Trim(), StringComparison.OrdinalIgnoreCase);
                var nameError = ValidateProfileName(request.ProfileName)
                    ?? (renamed ? ValidateNotMainAccountName(request.ProfileName, mainUser.Username) : null);
                if (nameError != null) return BadRequest(nameError);
                newName = request.ProfileName.Trim();
                newUsername = $"{mainUser.Username}_{newName.Replace(" ", "")}";
            }

            // The row is read again under the lock, for its current name and picture. The account
            // lookups stay outside it: they are database reads, and the lock is the whole plugin's
            // (r2-11-05). This narrows the window for a delete or rename by someone else; it does not
            // close it, so the write below looks again and takes back a picture it wrote for a profile
            // that is gone (r3-03-01).
            string? currentName;
            string? currentImage;
            lock (ConfigLock)
            {
                var current = config.Mappings.FirstOrDefault(m => m.ProfileUserId == callerId.Value);
                if (current == null) return NotFound("Profile not found.");
                currentName = current.ProfileName;
                currentImage = current.ProfileImage;
            }
            if (newName != null)
            {
                // Another account's username is allowed (ProfileNameRewriter.ClashMarker); a name the
                // household already has is not, and that is this check on the system username.
                if (!string.Equals(user.Username, newUsername, StringComparison.OrdinalIgnoreCase)
                    && GetAllUsers().Any(u => u.Id != user.Id && string.Equals(u.Username, newUsername, StringComparison.OrdinalIgnoreCase)))
                {
                    return BadRequest("A profile with this name already exists.");
                }
            }

            string? newImageUrl = null;
            var imageChanged = false;
            // As in UpdateProfile: a file written under this profile's name by this request.
            var imageWritten = false;
            if (!string.IsNullOrEmpty(request.AvatarLibraryId))
            {
                var copied = CopyLibraryAvatarToProfile(callerId.Value, request.AvatarLibraryId);
                if (copied.Error != null) return BadRequest(copied.Error);
                newImageUrl = copied.Url;
                imageChanged = true;
                imageWritten = true;
            }
            else if (request.ProfileImage != null)
            {
                var saved = SaveProfileImage(callerId.Value, request.ProfileImage, request.ProfileImageThumb, currentImage);
                if (saved.Error != null) return BadRequest(saved.Error);
                newImageUrl = saved.Url;
                imageChanged = true;
                imageWritten = request.ProfileImage.StartsWith("data:image/", StringComparison.OrdinalIgnoreCase) && newImageUrl != null;
            }

            if (newUsername != null && !string.Equals(user.Username, newUsername, StringComparison.OrdinalIgnoreCase))
            {
                user.Username = newUsername;
                try
                {
                    await _userManager.UpdateUserAsync(user).ConfigureAwait(false);
                }
                catch
                {
                    DiscardNewImage(callerId.Value, imageWritten);
                    throw;
                }
            }

            string? renamedTo = null;
            var householdOf = Guid.Empty;
            var gone = false;
            lock (ConfigLock)
            {
                var row = config.Mappings.FirstOrDefault(m => m.ProfileUserId == callerId.Value);
                gone = row == null;
                if (row != null)
                {
                    householdOf = row.MasterUserId;
                    if (newName != null)
                    {
                        if (!string.Equals(row.ProfileName, newName, StringComparison.Ordinal)) renamedTo = newName;
                        row.ProfileName = newName;
                    }
                    if (request.AvatarColor != null) row.AvatarColor = SanitizeAvatarColor(request.AvatarColor);
                    if (request.TransparentAvatar.HasValue) row.TransparentAvatar = request.TransparentAvatar.Value;
                    if (imageChanged) row.ProfileImage = newImageUrl;
                    Plugin.Instance?.SaveConfiguration();
                }
            }
            if (gone)
            {
                // Deleted while this ran. Its picture went with it, so the one just written would be a
                // file nothing points to.
                DiscardNewImage(callerId.Value, imageWritten);
                return NotFound("Profile not found.");
            }

            if (renamedTo != null) BonfireCampground.RaiseRenamed(householdOf, callerId.Value, renamedTo);

            return Ok();
        }

        /// <summary>
        /// Changes the signed-in profile's own PIN, given the current one (issue #50). Only a PIN
        /// the profile already has: adding one and taking one off stay with the main account, whose
        /// <c>update</c> can also reset this one at any time.
        /// <para>
        /// The current PIN is asked for even though the caller is signed in as the profile. Being
        /// signed in does not prove the PIN: a profile opened on the home network can skip it, and
        /// a television left on the profile is open to whoever picks up the remote. Guesses count
        /// against the same allowance as the switcher's, per address and per profile, so this is
        /// not a second, unthrottled way to try PINs.
        /// </para>
        /// </summary>
        [HttpPost("me/pin")]
        [ProducesResponseType(StatusCodes.Status200OK)]
        [ProducesResponseType(StatusCodes.Status400BadRequest)]
        [ProducesResponseType(StatusCodes.Status401Unauthorized)]
        [ProducesResponseType(StatusCodes.Status404NotFound)]
        [ProducesResponseType(StatusCodes.Status429TooManyRequests)]
        public async Task<ActionResult> ChangeOwnPin([FromBody] ChangeOwnPinRequest request)
        {
            var callerId = GetCurrentUserId();
            if (callerId == null) return Unauthorized();
            if (request == null) return BadRequest("Missing request body.");

            // A copy: read here, written below under the lock against the live row.
            var config = ReadConfigSnapshot();
            if (config == null) return BadRequest("Plugin configuration missing.");

            // Exactly a sub-profile, as for /me. A main account has update and its own PIN rules.
            var mapping = config.Mappings.FirstOrDefault(m => m.ProfileUserId == callerId.Value);
            if (mapping == null || mapping.MasterUserId == Guid.Empty || mapping.MasterUserId == callerId.Value)
                return Unauthorized("Only a profile can change its own PIN.");

            if (string.IsNullOrEmpty(mapping.PinHash))
                return BadRequest("This profile has no PIN. The main account can add one.");

            // Checked before the current PIN, so a malformed new one spends no guess.
            if (string.IsNullOrEmpty(request.NewPin) || !IsValidPin(request.NewPin))
                return BadRequest("PIN code must be a numeric value between 4 and 8 digits.");

            var ip = HttpContext.Connection.RemoteIpAddress?.ToString() ?? "127.0.0.1";
            var rateLimitKey = $"{ip}_{callerId.Value}";
            var limited = BeginPinAttempt(rateLimitKey, callerId.Value);
            if (limited != null) return limited;

            // The hash the PIN was checked against, and what it became if the check upgraded a
            // legacy hash. The write below goes ahead only while the live row still holds one of
            // them: a main account that reset this PIN meanwhile is not overwritten by a request
            // that proved the old one.
            var checkedHash = mapping.PinHash;
            if (!VerifyPinAndUpgrade(request.CurrentPin, mapping))
            {
                LogRefusal("PIN change refused, wrong current PIN", callerId.Value);
                return BadRequest("Invalid PIN.");
            }
            EndPinAttempt(rateLimitKey, callerId.Value);
            var upgradedHash = mapping.PinHash;

            // Hashed before the lock: PBKDF2 takes tens of milliseconds.
            var newHash = HashPin(request.NewPin);
            string name;
            lock (ConfigLock)
            {
                var row = Plugin.Instance?.Configuration?.Mappings.FirstOrDefault(m => m.ProfileUserId == callerId.Value);
                if (row == null) return NotFound("Profile not found.");
                if (!string.Equals(row.PinHash, checkedHash, StringComparison.Ordinal)
                    && !string.Equals(row.PinHash, upgradedHash, StringComparison.Ordinal))
                {
                    return BadRequest("Invalid PIN.");
                }

                row.PinHash = newHash;
                name = row.ProfileName;
                Plugin.Instance?.SaveConfiguration();
            }

            LogActivity(name + " changed its PIN", "PinChanged", callerId.Value);
            // Another household that opened it with the old PIN is out (R-1302b), as when the main
            // account changes it.
            await SignOutAfterPinChangeAsync(callerId.Value).ConfigureAwait(false);
            return Ok();
        }
    }
}

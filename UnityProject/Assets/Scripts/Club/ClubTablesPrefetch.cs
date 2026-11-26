using System.Collections.Generic;
using Cysharp.Threading.Tasks;
using UnityEngine;
using ClubPoker.Auth;
using ClubPoker.Networking.Models;

/// <summary>
/// Starts a club's table-list fetch the moment the club is tapped, so it runs
/// while ClubScene loads instead of after. ShowClubTableScreenScript.LoadTables
/// takes the result with <see cref="TryTake"/>; if nothing takes it within
/// <see cref="MaxAgeSeconds"/> it's dropped and LoadTables fetches as usual.
///
/// Call <see cref="Start"/> only where Scene_Club is about to open — not from
/// ClubContext.SelectClub, which also runs in places that never show the list.
/// </summary>
public static class ClubTablesPrefetch
{
    /// Older than this and the list may be stale — fetch fresh instead.
    private const float MaxAgeSeconds = 10f;

    private static string _clubId;
    private static UniTask<List<ClubTableData>> _fetch;
    private static float _startedAt = -1f;

    public static void Start(string clubId)
    {
        if (AuthManager.Instance == null || string.IsNullOrEmpty(clubId))
            return;

        _clubId = clubId;
        _startedAt = Time.realtimeSinceStartup;

        // Preserve: a UniTask can be awaited only once, and this one is created
        // here but awaited later by the club screen.
        _fetch = AuthManager.Instance.GetClubTablesAsync(clubId).Preserve();
    }

    /// <summary>
    /// The prefetched list for <paramref name="clubId"/>, if one was started
    /// recently. One use only: a later call returns false and the caller fetches.
    /// Like GetClubTablesAsync, the result is null when the fetch failed.
    /// </summary>
    public static bool TryTake(string clubId, out UniTask<List<ClubTableData>> fetch)
    {
        bool usable = _startedAt >= 0f &&
                      _clubId == clubId &&
                      Time.realtimeSinceStartup - _startedAt <= MaxAgeSeconds;

        fetch = usable ? _fetch : default;

        _clubId = null;
        _startedAt = -1f;
        _fetch = default;

        return usable;
    }
}

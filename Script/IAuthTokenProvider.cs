using System.Threading.Tasks;

namespace ETServerSystem
{
    /// <summary>
    /// Supplies the Bearer access token the HTTP layer attaches to every request,
    /// and knows how to refresh it. Implemented on the game side (it owns the
    /// /auth/login + /auth/refresh calls and the token store); the base
    /// <see cref="ETHttpServerService"/> only consumes this interface so it stays
    /// free of any knowledge about the auth routes.
    ///
    /// When no provider is supplied the HTTP layer falls back to the legacy
    /// x-device-id-only behaviour, so callers that predate token auth keep working.
    /// </summary>
    public interface IAuthTokenProvider
    {
        /// <summary>
        /// The current access token, or null/empty when the caller is not logged
        /// in yet. Returned as-is (no network call) — the base layer attaches it as
        /// <c>Authorization: Bearer</c> only when non-empty.
        /// </summary>
        string GetAccessToken();

        /// <summary>
        /// Attempt to obtain a fresh access token after the server rejected the
        /// current one with 401. Returns true when a new token is now available
        /// (the caller should retry once). Must be safe to call concurrently — the
        /// refresh token rotates on use, so implementations serialise refreshes and
        /// let late callers reuse the token the winner just fetched.
        /// </summary>
        Task<bool> TryRefreshAsync();

        /// <summary>
        /// Called when the server answered 403. Refreshing cannot recover from a
        /// ban — it bumped the token version — so implementations should surface
        /// it rather than retry.
        /// </summary>
        /// <param name="responseBody">
        /// The raw 403 body, when the caller has it. 403 is not a single
        /// condition: the server uses it for a banned account, a hard IP/country
        /// block, and a shadow ban that only closes the exchange gate. The body
        /// carries the machine-readable reason, and implementations need it to
        /// tell a session ban (kick the player) from a shadow ban (let them play).
        /// </param>
        void OnAuthRejected(string responseBody = null);
    }
}

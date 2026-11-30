-- Run on a restored copy of production, never on production itself.
--
-- A dump carries every user's live Träwelling tokens and the id of their production webhook.
-- Träwelling rotates refresh tokens on use, so a copy that refreshes one silently disconnects
-- production; and disconnecting in the copy would delete production's webhook upstream, which
-- stops live sync there. Forget all of it. What was already stored (username, last sweep, the
-- inbox, tag mappings) stays, so the copy still shows the user's Träwelling history.
--
-- To use Träwelling in the copy, connect again from its profile page: that is a separate grant
-- for the copy alone, and production's tokens are not touched.
UPDATE Users
SET TrawellingAccessToken = NULL,
    TrawellingRefreshToken = NULL,
    TrawellingTokenExpiresAt = NULL,
    TraewellingWebhookId = NULL,
    TraewellingWebhookSecret = NULL,
    TraewellingWebhookCreatedAt = NULL
WHERE TrawellingAccessToken IS NOT NULL
   OR TrawellingRefreshToken IS NOT NULL
   OR TraewellingWebhookId IS NOT NULL
   OR TraewellingWebhookSecret IS NOT NULL;

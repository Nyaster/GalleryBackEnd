# Endpoint behavior chart

Routes are relative to the API host. **Guest** means the caller may omit credentials. On guest browsing routes, an invalid supplied bearer token returns 401, ineligible media returns 404, and anonymous requests share an IP rate limit. **Member** means a valid access token is required. Named permissions are effective account grants. The [project map](PROJECT_MAP.md) explains shared visibility, moderation, storage and session rules.

## Accounts and recovery

| Method and route | Access | Behavior |
|---|---|---|
| POST `/api/auth/register` | Public | Create an account, return its access token and user data, and set the refresh cookie (201). |
| POST `/api/auth/login` | Public | Validate login and password, return the access token and user data, and set the refresh cookie. |
| POST `/api/auth/refresh` | Refresh cookie | Rotate the session cookie and issue a new access token. A missing or invalid cookie returns 401. |
| POST `/api/auth/playback-cookie` | Member with bearer token | Issue the HttpOnly, SameSite=Strict `gallery_playback` cookie (204), valid for up to five minutes and capped by bearer expiry. The `Playback-Cookie-Expires` header gives the UTC expiry for renewal. |
| POST `/api/auth/logout` | Public | Revoke the supplied refresh session if present and clear the refresh and playback cookies (204). |
| GET `/api/auth/me` | Member | Read the current profile, permissions, enrollment, backup-code count and upload access. |
| POST `/api/auth/authenticator/setup` | Member | Start enrollment or replacement. Return the setup ID, manual key, authenticator URI and expiry. |
| POST `/api/auth/authenticator/confirm` | Member | Verify the pending setup and app code, enable the authenticator and return ten backup codes once. |
| POST `/api/auth/authenticator/backup-codes` | Member | Verify credentials, invalidate the old backup codes and return a fresh set. |
| POST `/api/auth/authenticator/remove` | Member | Verify credentials, unlink the authenticator and invalidate backup codes (204). |
| POST `/api/auth/recover` | Public | Reset the password with an app or backup code and revoke refresh sessions. Backup-code recovery also unlinks the authenticator (204). |
| PUT `/api/users/me/content-preferences` | Member | Save the account's Display all content setting and return the updated profile. |

## Gallery, interactions and feeds

Cards return the nullable `description` field. Uploads accept up to 4096 UTF-8 bytes of description text. Surrounding whitespace is trimmed and blank descriptions become null.

Cards expose approved author names in `authors`. An explicit nonblank `author` replaces author tags in the submitted set and counts toward the 20-tag limit. For example, `GET /api/images?author=Ren&tags=portrait` returns portraits credited to Ren.

Lists that accept `includeVideos` default to still images. Set it on the first For Me request only. Image detail and content use the same media ID for stills and clips. For signed-in native playback, add `playback=1` to the supplied playback URL. On gallery and moderation content GET and HEAD, this requires a valid bearer or playback cookie and returns 401 when both are absent. An explicit Authorization header takes precedence. Ordinary content URLs ignore the cookie. Each range request checks current access.

| Method and route | Access | Behavior |
|---|---|---|
| GET `/api/images` | Guest | Page discoverable cards by kind, included/excluded tags, exact approved author name (`author`, case-insensitive), AI usage and sort. Newest uses the first import time for scraped images when recorded and the upload date otherwise. Random sort returns a seed for subsequent pages. |
| POST `/api/images` | Member with upload access | Validate a multipart image with optional `author` credit and plain-text `description`, store it and return the created card and detail URL (201). |
| POST `/api/videos` | Member with upload access | Stream and validate a multipart clip with optional `author` credit and plain-text `description`, generate its poster and return the created gallery card (201). Disabled uploads return 404. |
| GET `/api/images/{id}` | Guest | Return a readable card with interaction totals and viewer-specific action flags. |
| GET `/api/images/{id}/content` | Guest | Serve the original, JPEG or preview. Clip originals support byte ranges and `If-Range`. JPEG and preview return the same clip poster. All formats use `Cache-Control: private, no-cache` with strong ETags for stored originals and clip posters and weak ETags for generated stills. A matching `If-None-Match` returns 304 after the access checks. |
| HEAD `/api/images/{id}/content` | Guest | Apply the same format, visibility, conditional request and range checks and return headers only. |
| POST `/api/images/{id}/views` | Guest | Buffer an open of a readable item. Owner opens are ignored. Guest opens count toward total views only (204). |
| GET `/api/images/{id}/views/daily` | Guest | Return new unique viewers per UTC date, including zero days. Defaults to 30 days or accepts an inclusive from/through range of up to 366 days. |
| GET `/api/images/{id}/recommendations` | Guest | Page similar eligible media for a readable source. A source without an embedding returns 409. |
| GET `/api/images/for-me` | Member | Start a personalized feed or continue with its protected cursor. Resending filters or page size with the cursor returns 400. |
| PUT `/api/images/{id}/tags` | Owner or `imageTags.editAny` | Submit a full replacement with an optional `author` credit. Direct edits and eligible owner bypasses apply immediately (200). Otherwise queue one pending proposal (202). |
| GET `/api/images/{id}/tag-changes` | Owner or `imageTags.review` | Page the image's tag change and review history. |
| DELETE `/api/images/{id}` | Owner or `images.hideAny` | Soft-hide the item by recording its deletion time (204). |
| POST `/api/images/{id}/restore` | Owner or `images.restoreAny` | Restore an accessible hidden item to pending review. Return a readable card (200) or an empty success (204). |
| POST `/api/images/{id}/publish` | Owner or `images.publishAny` | Change an accessible private item to gallery visibility, preserving moderation status. Return a readable card (200) or 204. |
| GET `/api/images/{imageId}/comments` | Guest | Page visible comments for a public, viewer-eligible image. |
| POST `/api/images/{imageId}/comments` | Member | Add a comment to an eligible public image and return it (201). An active writing restriction returns 403. |
| DELETE `/api/comments/{commentId}` | Comment author | Soft-delete the author's comment (204). |
| PUT `/api/images/{imageId}/likes/me` | Member | Set the caller's like on an eligible public image and return the like summary. |
| DELETE `/api/images/{imageId}/likes/me` | Member | Clear the caller's like and return the like summary. |
| GET `/api/users/me/images` | Member | Page the caller's uploads. Set `includeHidden=true` to include soft-hidden items. |
| GET `/api/users/me/liked-images` | Member | Page currently eligible images liked by the caller, most recently liked first. |
| GET `/api/tags/suggestions` | Guest | Suggest approved tags by prefix, ordered by usage on discoverable items. |
| GET `/api/discovery/{collection}` | Guest | Page most-liked, most-commented or new-uploads for a UTC date (today by default). Return the filtered collection total and overall discoverable count. |
| GET `/api/rankings/{period}` | Member | Page live Daily, Weekly or Monthly like-delta rankings. Supply a completed UTC period start to read its archive. A missing archive returns 404. |
| GET `/api/announcement` | Member | Read the current announcement. An empty announcement has null content and timestamp. |
| POST `/api/feedback` | Member | Save feedback with its author and return the created entry (201). |

## Moderation and operations

| Method and route | Permission | Behavior |
|---|---|---|
| GET `/api/admin/images/pending` | `images.reviewQueue` | Page items awaiting moderation. |
| GET `/api/admin/images/hidden` | `images.reviewQueue` | Page soft-hidden items. |
| GET `/api/admin/images/{id}/content` | `images.reviewQueue` or `images.readRestricted` | Serve review media. Queue-only access allows still previews and clip playback/posters for queue items. Restricted readers can also retrieve still originals and JPEGs. Stills and clips use the same ETag, revalidation and range behavior as gallery content, subject to review access checks. |
| HEAD `/api/admin/images/{id}/content` | Same as review GET | Return review content headers under the same media, format, conditional request and range checks. |
| PATCH `/api/admin/images/{id}/moderation` | `images.moderate` for status, `images.classifyAi` for AI usage | Update the authorized fields on an accessible, non-hidden item. Status writes require expectedStatus. Stale decisions return 409. Success returns a readable card or 204. |
| GET `/api/admin/tags` | `tags.moderate` | Page global tags by moderation status, pending by default. |
| PATCH `/api/admin/tags/{id}/moderation` | `tags.moderate` | Set a global tag's moderation status. Rejecting a tag removes its associations and records affected changes. |
| GET `/api/admin/tag-changes` | `imageTags.review` | Page tag changes with optional status, image and editor filters. |
| PATCH `/api/admin/tag-changes/{id}/moderation` | `imageTags.review` | Approve or reject a pending replacement, or revert an eligible approved replacement. Conflicting decisions return 409. |
| PUT `/api/admin/announcement` | `announcements.manage` | Create or replace the singleton announcement and return its content and update time. |
| DELETE `/api/admin/announcement` | `announcements.manage` | Clear the announcement, including when already empty (204). |
| GET `/api/admin/feedback` | `feedback.read` | Page submitted feedback with author information. |
| POST `/api/admin/scrape-runs` | `scraping.run` | Queue an incremental or full scrape with an optional download cap and return its status URL (202). Disabled scraping returns 400. |
| GET `/api/admin/scrape-runs/{id}` | `scraping.run` | Read a run by GUID, including status, progress counters and errors. |
| GET `/api/admin/users/{id}/upload-permission` | `uploads.manageAccess` | Read the target account's manual upload approval, block and effective access. |
| PUT `/api/admin/users/{id}/upload-permission` | `uploads.manageAccess` | Update the account's manual approval/block settings and return its upload access. |
| DELETE `/api/admin/comments/{commentId}` | `comments.deleteAny` | Soft-delete another user's or the caller's comment and record the actor (204). |
| GET `/api/admin/users/{id}/comment-restriction` | `comments.manageRestrictions` | Read the account's comment-writing restriction. |
| PUT `/api/admin/users/{id}/comment-restriction` | `comments.manageRestrictions` | Set or replace a timed or indefinite comment-writing restriction. |
| DELETE `/api/admin/users/{id}/comment-restriction` | `comments.manageRestrictions` | Clear the account's comment-writing restriction (204). |

## Access management

Every action below requires `roles.manage`.

| Method and route | Behavior |
|---|---|
| GET `/api/admin/access/accounts` | Search accounts by login for assignment management. |
| GET `/api/admin/access/accounts/{id}/roles` | Read the target account and its assigned roles. |
| PUT `/api/admin/access/accounts/{id}/roles` | Replace assigned role IDs. Stale expectedRoleIds return 409. Configuration can require this baseline. |
| GET `/api/admin/access/accounts/{id}/permissions` | Read effective permissions and roles for the account. |
| GET `/api/admin/access/roles` | List role definitions, grants, versions, protection flags and member counts. |
| POST `/api/admin/access/roles` | Create a custom role with the requested grants (201). |
| GET `/api/admin/access/roles/{id}/members` | Page the role's members by login. |
| PUT `/api/admin/access/roles/{id}` | Replace an editable role's name and grants using expectedVersion. Stale versions return 409. |
| DELETE `/api/admin/access/roles/{id}` | Delete an unassigned editable role (204). Protected or assigned roles return 409. |
| GET `/api/admin/access/permissions` | List recognized permission keys and descriptions. |
| GET `/api/admin/access/audit` | Page role definition and assignment changes, newest first. |

## Content visibility rules

Every action below requires `visibilityRules.manage`.

| Method and route | Behavior |
|---|---|
| GET `/api/admin/content-visibility-rules` | List configured tag rules. |
| GET `/api/admin/content-visibility-rules/tags` | Page approved tags available for rule definitions. |
| GET `/api/admin/content-visibility-rules/{id}` | Read one rule and its tags. |
| POST `/api/admin/content-visibility-rules` | Create a rule from approved tag IDs and return its location (201). |
| PUT `/api/admin/content-visibility-rules/{id}` | Replace an existing rule's tag set and return the updated rule. |
| DELETE `/api/admin/content-visibility-rules/{id}` | Remove the rule (204). |

## Host endpoints

| Route | Behavior |
|---|---|
| `/health/live` | Public liveness probe. A GET checks that the host responds. The mapping accepts all HTTP methods. |
| `/health/ready` | Public readiness probe. A GET checks PostgreSQL connectivity and returns 503 when unhealthy. The mapping accepts all HTTP methods. |
| GET `/openapi/{documentName}.json` | Development only. Serve the generated OpenAPI document (default name `v1`). |

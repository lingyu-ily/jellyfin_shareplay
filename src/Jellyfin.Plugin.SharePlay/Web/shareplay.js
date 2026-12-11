(function () {
    'use strict';

    var cfg = window.__JELLYFIN_SHAREPLAY_CONFIG__;
    if (!cfg || !cfg.enabled) {
        return;
    }

    var ACTIVE_SESSION_KEY = 'jf_shareplay_active';
    var PREV_CREDS_KEY = 'jf_shareplay_prev_creds';
    var EXPLICIT_LOGIN_KEY = 'jf_guest_explicit_login';
    var DETAIL_BTN_ID = 'jf-shareplay-detail-btn';
    var MODAL_ID = 'jf-shareplay-modal-overlay';
    var PLAYBACK_MODAL_ID = 'jf-shareplay-playback-modal';
    var VIEWER_BANNER_ID = 'jf-shareplay-viewer-banner';
    var EXPIRED_OVERLAY_ID = 'jf-shareplay-expired-overlay';
    var EXPIRED_HEADER = 'x-jellyfin-shareplay-expired';
    var BLOCKED_HEADER = 'x-jellyfin-shareplay-blocked';
    var PLAYBACK_BLOCKED_HEADER = 'x-jellyfin-shareplay-playback-blocked';

    var nativeFetch = window.fetch ? window.fetch.bind(window) : null;
    var capabilitiesCache = { key: null, data: null, inFlight: false };
    var itemInfoCache = {};
    var activeViewerSession = null;
    var viewerStatusCheckedForToken = null;
    var countdownIntervalId = null;
    var syncScheduled = false;
    var expiredHandled = false;

    function normalizeId(value) {
        return (value || '').toLowerCase().replace(/-/g, '');
    }

    function readCredentials() {
        try {
            var raw = window.localStorage.getItem('jellyfin_credentials');
            return raw ? JSON.parse(raw) : null;
        } catch (_) {
            return null;
        }
    }

    function getCurrentServerEntry() {
        var creds = readCredentials();
        if (!creds || !Array.isArray(creds.Servers) || creds.Servers.length === 0) {
            return null;
        }
        var targetServerId = normalizeId(cfg.serverId);
        var currentOrigin = (window.location && window.location.origin ? window.location.origin : '').toLowerCase();
        var fallbackByOrigin = null;
        var fallbackFirst = null;

        for (var i = 0; i < creds.Servers.length; i++) {
            var s = creds.Servers[i];
            if (!s) {
                continue;
            }
            if (!fallbackFirst) {
                fallbackFirst = s;
            }
            if (targetServerId && s.Id && normalizeId(s.Id) === targetServerId) {
                return s;
            }
            if (!fallbackByOrigin && currentOrigin) {
                var manual = (s.ManualAddress || '').toLowerCase();
                var local = (s.LocalAddress || '').toLowerCase();
                if ((manual && manual.indexOf(currentOrigin) === 0)
                    || (local && local.indexOf(currentOrigin) === 0)) {
                    fallbackByOrigin = s;
                }
            }
        }
        return fallbackByOrigin || fallbackFirst;
    }

    function isShareViewerAccount(entry) {
        if (!entry || !entry.AccessToken || !entry.UserId) {
            return false;
        }
        if (cfg.shareUserId && normalizeId(entry.UserId) === normalizeId(cfg.shareUserId)) {
            return true;
        }
        var stored = readStoredViewerSession();
        return !!(stored && stored.shareUserId && normalizeId(entry.UserId) === normalizeId(stored.shareUserId));
    }

    function readStoredViewerSession() {
        try {
            var raw = window.sessionStorage.getItem(ACTIVE_SESSION_KEY);
            return raw ? JSON.parse(raw) : null;
        } catch (_) {
            return null;
        }
    }

    function saveStoredViewerSession(session) {
        try {
            window.sessionStorage.setItem(ACTIVE_SESSION_KEY, JSON.stringify(session));
        } catch (_) {
            // Ignore storage errors
        }
    }

    function buildApiUrl(path) {
        return (cfg.baseUrl || '') + path;
    }

    function buildAuthHeaders(token) {
        var headers = { 'Accept': 'application/json' };
        if (token) {
            headers['Authorization'] = 'MediaBrowser Token="' + token + '"';
        }
        return headers;
    }

    function parseDetailsItemIdFromHash(hashValue) {
        var hash = hashValue || window.location.hash || '';
        var lower = hash.toLowerCase();
        if (lower.indexOf('details') === -1 && lower.indexOf('itemdetails') === -1) {
            return null;
        }
        var qIndex = hash.indexOf('?');
        if (qIndex < 0) {
            return null;
        }
        var queryPart = hash.slice(qIndex + 1);
        var params = new URLSearchParams(queryPart);
        var id = params.get('id') || params.get('Id');
        return id ? id.trim() : null;
    }

    function isVideoPlayerRoute(hashValue) {
        var hash = (hashValue || window.location.hash || '').toLowerCase();
        return hash.indexOf('/video') !== -1 || hash.indexOf('#!video') !== -1;
    }

    function isQueueRoute(hashValue) {
        var hash = (hashValue || window.location.hash || '').toLowerCase();
        return hash.indexOf('/queue') !== -1 || hash.indexOf('#!queue') !== -1;
    }

    function isRestrictedAdminRoute(hashValue) {
        var hash = (hashValue || window.location.hash || '').toLowerCase();
        return hash.indexOf('dashboard') !== -1
            || hash.indexOf('mypreferences') !== -1
            || hash.indexOf('userprofile') !== -1
            || hash.indexOf('addserver') !== -1
            || hash.indexOf('selectserver') !== -1
            || hash.indexOf('wizard') !== -1;
    }

    function isBrowseModeEnabled(session) {
        if (session && typeof session.allowBrowseOtherItems === 'boolean') {
            return session.allowBrowseOtherItems;
        }
        return cfg.allowBrowseOtherItems === true;
    }

    function getEffectiveScopeKind(session) {
        if (!session || !session.scopeKind) {
            return 'SingleItem';
        }
        var kind = String(session.scopeKind);
        if (kind === 'Series' || kind === 'Season') {
            return kind;
        }
        return 'SingleItem';
    }

    function isCollectionScope(session) {
        var kind = getEffectiveScopeKind(session);
        return kind === 'Series' || kind === 'Season';
    }

    function getRootBackButtonLabel(session) {
        var kind = getEffectiveScopeKind(session);
        if (kind === 'Season') {
            return '返回本季';
        }
        if (kind === 'Series') {
            return '返回節目';
        }
        return '返回分享影片';
    }

    function isAllowedNavigationItem(session, itemId) {
        if (!session || !itemId) {
            return false;
        }
        var normalizedTarget = normalizeId(itemId);
        if (!normalizedTarget) {
            return false;
        }
        if (session.itemId && normalizeId(session.itemId) === normalizedTarget) {
            return true;
        }
        if (Array.isArray(session.allowedNavigationItemIds)) {
            for (var i = 0; i < session.allowedNavigationItemIds.length; i++) {
                if (normalizeId(session.allowedNavigationItemIds[i]) === normalizedTarget) {
                    return true;
                }
            }
        }
        return false;
    }

    function isAllowedPlaybackTarget(session, itemId) {
        if (!session || !itemId) {
            return false;
        }
        var normalizedTarget = normalizeId(itemId);
        if (!normalizedTarget) {
            return false;
        }
        if (Array.isArray(session.allowedPlayableItemIds)) {
            for (var i = 0; i < session.allowedPlayableItemIds.length; i++) {
                if (normalizeId(session.allowedPlayableItemIds[i]) === normalizedTarget) {
                    return true;
                }
            }
        }
        return isAllowedNavigationItem(session, itemId);
    }

    function buildRootDetailsHash(session) {
        var serverId = (session && session.serverId) || cfg.serverId || '';
        return '#/details?id=' + encodeURIComponent(session.itemId)
            + (serverId ? '&serverId=' + encodeURIComponent(serverId) : '');
    }

    function applyViewerScopeClasses(session, onRoot) {
        var root = document.documentElement;
        var kind = getEffectiveScopeKind(session);
        root.classList.toggle('jf-shareplay-scope-series', kind === 'Series');
        root.classList.toggle('jf-shareplay-scope-season', kind === 'Season');
        root.classList.toggle('jf-shareplay-on-root', !!onRoot);
        root.classList.toggle('jf-shareplay-browse', isBrowseModeEnabled(session));
    }

    function clearViewerModeClasses() {
        closePlaybackBlockedModal();
        document.documentElement.classList.remove(
            'jf-shareplay-mode',
            'jf-shareplay-in-player',
            'jf-shareplay-scope-series',
            'jf-shareplay-scope-season',
            'jf-shareplay-on-root',
            'jf-shareplay-browse'
        );
    }

    function copyTextToClipboard(text) {
        if (navigator.clipboard && typeof navigator.clipboard.writeText === 'function') {
            return navigator.clipboard.writeText(text).catch(function () {
                return fallbackCopy(text);
            });
        }
        return Promise.resolve(fallbackCopy(text));
    }

    function fallbackCopy(text) {
        var ta = document.createElement('textarea');
        ta.value = text;
        ta.style.position = 'fixed';
        ta.style.opacity = '0';
        document.body.appendChild(ta);
        ta.select();
        try {
            document.execCommand('copy');
        } catch (_) {
            // Ignore
        }
        document.body.removeChild(ta);
    }

    function formatRemaining(expiresAtUtc) {
        var diffMs = new Date(expiresAtUtc).getTime() - Date.now();
        if (isNaN(diffMs) || diffMs <= 0) {
            return '已到期';
        }
        var totalSec = Math.floor(diffMs / 1000);
        var days = Math.floor(totalSec / 86400);
        var hours = Math.floor((totalSec % 86400) / 3600);
        var mins = Math.floor((totalSec % 3600) / 60);
        var secs = totalSec % 60;
        var pad = function (n) { return n < 10 ? '0' + n : String(n); };
        if (days > 0) {
            return days + ' 天 ' + pad(hours) + ':' + pad(mins) + ':' + pad(secs);
        }
        return pad(hours) + ':' + pad(mins) + ':' + pad(secs);
    }

    // =========================================================================
    // Viewer Mode (Scoped SharePlay Session)
    // =========================================================================

    function stopAllActiveMedia() {
        try {
            var mediaEls = document.querySelectorAll('video, audio');
            for (var i = 0; i < mediaEls.length; i++) {
                try {
                    mediaEls[i].pause();
                    mediaEls[i].removeAttribute('src');
                    if (typeof mediaEls[i].load === 'function') {
                        mediaEls[i].load();
                    }
                } catch (_) {
                    // Ignore
                }
            }
        } catch (_) {
            // Ignore
        }
    }

    function clearSharePlayCredentials(restorePrevious) {
        var restored = false;
        try {
            var prev = window.sessionStorage.getItem(PREV_CREDS_KEY);
            window.sessionStorage.removeItem(ACTIVE_SESSION_KEY);
            window.sessionStorage.removeItem(PREV_CREDS_KEY);

            if (restorePrevious && prev) {
                window.localStorage.setItem('jellyfin_credentials', prev);
                restored = true;
            } else {
                var creds = readCredentials();
                if (creds && Array.isArray(creds.Servers)) {
                    var shareUid = normalizeId(cfg.shareUserId || (activeViewerSession && activeViewerSession.shareUserId));
                    var filtered = creds.Servers.filter(function (s) {
                        return !(s && s.UserId && normalizeId(s.UserId) === shareUid);
                    });
                    if (filtered.length > 0) {
                        window.localStorage.setItem('jellyfin_credentials', JSON.stringify({ Servers: filtered }));
                    } else {
                        window.localStorage.removeItem('jellyfin_credentials');
                    }
                }
            }
        } catch (_) {
            // Ignore
        }
        return restored;
    }

    function exitShareViewerMode() {
        stopAllActiveMedia();
        if (countdownIntervalId) {
            clearInterval(countdownIntervalId);
            countdownIntervalId = null;
        }
        clearSharePlayCredentials(true);
        activeViewerSession = null;
        clearViewerModeClasses();
        var banner = document.getElementById(VIEWER_BANNER_ID);
        if (banner && banner.parentNode) {
            banner.parentNode.removeChild(banner);
        }
        window.location.assign(buildApiUrl('/web/index.html'));
    }

    function closePlaybackBlockedModal() {
        var existing = document.getElementById(PLAYBACK_MODAL_ID);
        if (existing && existing.parentNode) {
            existing.parentNode.removeChild(existing);
        }
    }

    function navigateToNativeLoginFromShare() {
        closePlaybackBlockedModal();
        stopAllActiveMedia();
        if (countdownIntervalId) {
            clearInterval(countdownIntervalId);
            countdownIntervalId = null;
        }
        var serverId = (activeViewerSession && activeViewerSession.serverId) || cfg.serverId || '';
        try {
            window.sessionStorage.setItem(EXPLICIT_LOGIN_KEY, '1');
        } catch (_) {
            // Ignore storage errors
        }
        clearSharePlayCredentials(false);
        activeViewerSession = null;
        clearViewerModeClasses();
        var banner = document.getElementById(VIEWER_BANNER_ID);
        if (banner && banner.parentNode) {
            banner.parentNode.removeChild(banner);
        }
        var loginHash = '#/login.html' + (serverId ? '?serverid=' + encodeURIComponent(serverId) : '');
        var loginUrl = buildApiUrl('/web/index.html' + loginHash);
        window.location.hash = loginHash;
        if (typeof window.location.assign === 'function') {
            window.location.assign(loginUrl);
        }
        if (typeof window.location.reload === 'function') {
            window.location.reload();
        }
    }

    function showPlaybackBlockedModal() {
        if (!activeViewerSession || expiredHandled) {
            return;
        }
        if (document.getElementById(PLAYBACK_MODAL_ID)) {
            return;
        }

        var overlay = document.createElement('div');
        overlay.id = PLAYBACK_MODAL_ID;
        overlay.className = 'jf-sp-modal-overlay';
        overlay.setAttribute('role', 'dialog');
        overlay.setAttribute('aria-modal', 'true');
        overlay.setAttribute('aria-labelledby', 'jf-sp-playback-modal-title');

        var card = document.createElement('div');
        card.className = 'jf-sp-modal-card jf-sp-playback-modal-card';

        var title = document.createElement('h2');
        title.id = 'jf-sp-playback-modal-title';
        title.className = 'jf-sp-modal-title';
        title.textContent = '此分享連結僅授權播放指定內容';

        var shareTitle = activeViewerSession.itemName || '原分享內容';
        var msg = document.createElement('p');
        msg.className = 'jf-sp-modal-subtitle jf-sp-playback-modal-msg';
        msg.textContent = '您目前正在透過限時分享連結瀏覽媒體庫，僅可播放「' + shareTitle + '」。若需觀看其他電影或節目，請登入帳號。';

        var actions = document.createElement('div');
        actions.className = 'jf-sp-actions jf-sp-playback-actions';

        var closeModalAndRecover = function () {
            closePlaybackBlockedModal();
            if (isVideoPlayerRoute() && activeViewerSession && activeViewerSession.itemId) {
                if (window.history && typeof window.history.back === 'function' && window.history.length > 1) {
                    window.history.back();
                } else {
                    window.location.hash = buildRootDetailsHash(activeViewerSession);
                }
            }
        };

        var closeBtn = document.createElement('button');
        closeBtn.type = 'button';
        closeBtn.className = 'jf-sp-btn jf-sp-btn-secondary jf-sp-playback-close-btn';
        closeBtn.textContent = '關閉';
        closeBtn.addEventListener('click', closeModalAndRecover);

        var loginBtn = document.createElement('button');
        loginBtn.type = 'button';
        loginBtn.className = 'jf-sp-btn jf-sp-btn-outline jf-sp-playback-login-btn';
        loginBtn.textContent = '前往登入';
        loginBtn.addEventListener('click', navigateToNativeLoginFromShare);

        var backToSharedBtn = document.createElement('button');
        backToSharedBtn.type = 'button';
        backToSharedBtn.className = 'jf-sp-btn jf-sp-btn-primary jf-sp-playback-return-btn';
        var kind = getEffectiveScopeKind(activeViewerSession);
        backToSharedBtn.textContent = kind === 'Season'
            ? '回到分享本季'
            : (kind === 'Series' ? '回到分享節目' : '回到分享影片');
        backToSharedBtn.addEventListener('click', function () {
            closePlaybackBlockedModal();
            if (activeViewerSession && activeViewerSession.itemId) {
                window.location.hash = buildRootDetailsHash(activeViewerSession);
            }
        });

        actions.appendChild(closeBtn);
        actions.appendChild(loginBtn);
        actions.appendChild(backToSharedBtn);

        card.appendChild(title);
        card.appendChild(msg);
        card.appendChild(actions);
        overlay.appendChild(card);

        overlay.addEventListener('click', function (event) {
            if (event.target === overlay) {
                closeModalAndRecover();
            }
        });

        (document.body || document.documentElement).appendChild(overlay);
    }

    function showExpiredOverlay(reasonText) {
        if (expiredHandled) {
            return;
        }
        expiredHandled = true;
        closePlaybackBlockedModal();
        stopAllActiveMedia();
        if (countdownIntervalId) {
            clearInterval(countdownIntervalId);
            countdownIntervalId = null;
        }

        var hasPrev = false;
        try {
            hasPrev = !!window.sessionStorage.getItem(PREV_CREDS_KEY);
        } catch (_) {
            hasPrev = false;
        }
        clearSharePlayCredentials(false);

        if (document.getElementById(EXPIRED_OVERLAY_ID)) {
            return;
        }

        var overlay = document.createElement('div');
        overlay.id = EXPIRED_OVERLAY_ID;
        overlay.className = 'jf-sp-modal-overlay';
        overlay.setAttribute('role', 'alertdialog');
        overlay.setAttribute('aria-modal', 'true');

        var card = document.createElement('div');
        card.className = 'jf-sp-modal-card';
        card.style.maxWidth = '420px';
        card.style.textAlign = 'center';

        var title = document.createElement('h2');
        title.className = 'jf-sp-modal-title';
        title.textContent = '分享連結已失效';

        var msg = document.createElement('p');
        msg.className = 'jf-sp-modal-subtitle';
        msg.style.margin = '12px 0 22px 0';
        msg.style.fontSize = '0.95rem';
        msg.textContent = reasonText || '此限時分享連結已過期或已被分享者撤銷，無法繼續觀看。';

        var actions = document.createElement('div');
        actions.className = 'jf-sp-actions';
        actions.style.justifyContent = 'center';

        var btn = document.createElement('button');
        btn.type = 'button';
        btn.className = 'jf-sp-btn jf-sp-btn-primary';
        btn.textContent = hasPrev ? '返回我的 Jellyfin 帳號' : '關閉頁面';
        btn.addEventListener('click', function () {
            window.location.assign(buildApiUrl('/web/index.html'));
        });

        actions.appendChild(btn);
        card.appendChild(title);
        card.appendChild(msg);
        card.appendChild(actions);
        overlay.appendChild(card);
        (document.body || document.documentElement).appendChild(overlay);
    }

    function enforceViewerRouteGuard() {
        if (!activeViewerSession || !activeViewerSession.itemId || expiredHandled) {
            return;
        }

        var inPlayer = isVideoPlayerRoute();
        if (inPlayer) {
            document.documentElement.classList.add('jf-shareplay-in-player');
            applyViewerScopeClasses(activeViewerSession, false);
            return;
        }
        document.documentElement.classList.remove('jf-shareplay-in-player');

        var currentItemId = parseDetailsItemIdFromHash();
        var onRoot = !!(currentItemId && normalizeId(currentItemId) === normalizeId(activeViewerSession.itemId));

        if (isBrowseModeEnabled(activeViewerSession)) {
            if (isRestrictedAdminRoute()) {
                applyViewerScopeClasses(activeViewerSession, false);
                if (window.location.hash !== '#/home.html') {
                    window.location.hash = '#/home.html';
                }
                return;
            }
            applyViewerScopeClasses(activeViewerSession, onRoot);
            return;
        }

        if (isCollectionScope(activeViewerSession) && isQueueRoute()) {
            applyViewerScopeClasses(activeViewerSession, false);
            return;
        }

        if (currentItemId && isAllowedNavigationItem(activeViewerSession, currentItemId)) {
            applyViewerScopeClasses(activeViewerSession, onRoot);
            return;
        }

        applyViewerScopeClasses(activeViewerSession, true);
        var targetHash = buildRootDetailsHash(activeViewerSession);
        if (window.location.hash !== targetHash) {
            window.location.hash = targetHash;
        }
    }

    function ensureViewerBanner() {
        if (!activeViewerSession || expiredHandled) {
            return;
        }
        var banner = document.getElementById(VIEWER_BANNER_ID);
        if (!banner) {
            banner = document.createElement('div');
            banner.id = VIEWER_BANNER_ID;

            var dot = document.createElement('span');
            dot.className = 'jf-sp-dot';

            var text = document.createElement('span');
            text.className = 'jf-sp-banner-text';

            var rootBtn = document.createElement('button');
            rootBtn.type = 'button';
            rootBtn.className = 'jf-sp-root-btn';
            rootBtn.style.display = 'none';
            rootBtn.addEventListener('click', function () {
                if (activeViewerSession && activeViewerSession.itemId) {
                    window.location.hash = buildRootDetailsHash(activeViewerSession);
                }
            });

            var exitBtn = document.createElement('button');
            exitBtn.type = 'button';
            exitBtn.className = 'jf-sp-exit-btn';
            exitBtn.textContent = '退出分享';
            exitBtn.addEventListener('click', exitShareViewerMode);

            banner.appendChild(dot);
            banner.appendChild(text);
            banner.appendChild(rootBtn);
            banner.appendChild(exitBtn);
            (document.body || document.documentElement).appendChild(banner);
        }

        var rootBtnEl = banner.querySelector('.jf-sp-root-btn');
        if (rootBtnEl) {
            var showRootBtn = (isBrowseModeEnabled(activeViewerSession) || isCollectionScope(activeViewerSession))
                && !document.documentElement.classList.contains('jf-shareplay-on-root');
            rootBtnEl.style.display = showRootBtn ? '' : 'none';
            rootBtnEl.textContent = getRootBackButtonLabel(activeViewerSession);
        }

        var textEl = banner.querySelector('.jf-sp-banner-text');
        if (textEl && activeViewerSession.expiresAtUtc) {
            var remaining = formatRemaining(activeViewerSession.expiresAtUtc);
            textEl.textContent = '限時分享 · 剩餘 ' + remaining;
            if (remaining === '已到期') {
                showExpiredOverlay('此限時分享連結已到達有效期限，播放已自動停止。');
            }
        }

        if (!countdownIntervalId) {
            countdownIntervalId = window.setInterval(function () {
                ensureViewerBanner();
            }, 1000);
        }
    }

    function activateViewerMode(entry) {
        document.documentElement.classList.add('jf-shareplay-mode');
        removeDetailShareButton();

        if (!activeViewerSession) {
            var stored = readStoredViewerSession();
            if (stored && stored.itemId) {
                activeViewerSession = stored;
            }
        }

        if (activeViewerSession) {
            enforceViewerRouteGuard();
            ensureViewerBanner();
        }

        if (viewerStatusCheckedForToken === entry.AccessToken || !nativeFetch) {
            return;
        }

        viewerStatusCheckedForToken = entry.AccessToken;
        nativeFetch(buildApiUrl('/SharePlay/Public/SessionStatus'), {
            cache: 'no-store',
            headers: buildAuthHeaders(entry.AccessToken)
        })
            .then(function (res) { return res.ok ? res.json() : { active: false }; })
            .then(function (status) {
                if (!status || !status.active) {
                    showExpiredOverlay('此限時分享連結已過期或已被撤銷。');
                    return;
                }
                activeViewerSession = {
                    shareCode: status.shareCode,
                    itemId: status.itemId,
                    itemName: status.itemName,
                    scopeKind: status.scopeKind || 'SingleItem',
                    allowedNavigationItemIds: Array.isArray(status.allowedNavigationItemIds)
                        ? status.allowedNavigationItemIds
                        : [status.itemId],
                    allowedPlayableItemIds: Array.isArray(status.allowedPlayableItemIds)
                        ? status.allowedPlayableItemIds
                        : [status.itemId],
                    allowBrowseOtherItems: typeof status.allowBrowseOtherItems === 'boolean'
                        ? status.allowBrowseOtherItems
                        : (cfg.allowBrowseOtherItems === true),
                    expiresAtUtc: status.expiresAtUtc,
                    serverId: status.serverId || cfg.serverId,
                    shareUserId: status.shareUserId || cfg.shareUserId
                };
                saveStoredViewerSession(activeViewerSession);
                enforceViewerRouteGuard();
                ensureViewerBanner();
            })
            .catch(function () {
                // Keep existing stored state if transient network hiccup occurs
            });
    }

    function elementMatches(el, selector) {
        if (!el || el.nodeType !== 1) {
            return false;
        }
        if (typeof el.matches === 'function') {
            return el.matches(selector);
        }
        return false;
    }

    function elementClosest(el, selector) {
        if (!el || el.nodeType !== 1) {
            return null;
        }
        if (typeof el.closest === 'function') {
            return el.closest(selector);
        }
        return null;
    }

    function parseItemIdFromHref(href) {
        if (!href) {
            return null;
        }
        var qIndex = href.indexOf('?');
        if (qIndex < 0) {
            return null;
        }
        try {
            var params = new URLSearchParams(href.slice(qIndex + 1));
            var id = params.get('id') || params.get('Id');
            return id ? id.trim() : null;
        } catch (_) {
            return null;
        }
    }

    function findPlayTriggerClickable(target) {
        if (!target || target.nodeType !== 1) {
            return null;
        }

        if (elementClosest(target, '#' + PLAYBACK_MODAL_ID)
            || elementClosest(target, '#' + VIEWER_BANNER_ID)
            || elementClosest(target, '#' + EXPIRED_OVERLAY_ID)
            || elementClosest(target, '#' + MODAL_ID)) {
            return null;
        }

        if (isVideoPlayerRoute()
            || elementClosest(target, '.videoOsdBottom, .osdControls, .videoPlayerContainer')) {
            return null;
        }

        var clickable = elementClosest(
            target,
            'button, a, [role="button"], [data-action], .cardOverlayFab-primary, .btnPlay, .btnResume, .btnPlayTrailer, .btnShuffle, .playButton'
        );
        if (!clickable) {
            return null;
        }

        var action = (clickable.getAttribute('data-action') || '').toLowerCase();
        if (action === 'play'
            || action === 'resume'
            || action === 'playallfromhere'
            || action === 'shuffle'
            || action === 'instantmix'
            || action === 'playtrailer') {
            return clickable;
        }

        if (elementMatches(clickable, '.btnPlay, .btnResume, .btnPlayTrailer, .btnShuffle, .cardOverlayFab-primary, .playButton')) {
            return clickable;
        }

        if (elementClosest(clickable, '.cardOverlayContainer, .mainDetailButtons, .detailButton, .listItem, .chapterCard, .MuiCard-root')
            && typeof clickable.querySelector === 'function') {
            var iconEl = clickable.querySelector('.material-icons, .material-symbols-outlined, .detailButton-icon');
            if (iconEl) {
                var iconText = (iconEl.textContent || '').trim().toLowerCase();
                if (iconText === 'play_arrow'
                    || iconText === 'play_circle'
                    || iconText === 'play_circle_filled'
                    || iconText === 'shuffle') {
                    return clickable;
                }
            }
        }

        return null;
    }

    function resolvePlayTriggerItemId(clickable) {
        if (!clickable) {
            return null;
        }

        // 1. Prefer nearest explicit data-id / data-itemid on the button, card, or list item
        var idHost = elementClosest(clickable, '[data-id], [data-itemid]');
        if (idHost) {
            var directId = idHost.getAttribute('data-id') || idHost.getAttribute('data-itemid');
            if (directId && directId.trim()) {
                return directId.trim();
            }
        }

        // 2. If inside a card or list item, check its link href instead of falling back to the page's details hash
        var cardOrRow = elementClosest(clickable, '.card, .listItem, .MuiCard-root');
        if (cardOrRow && typeof cardOrRow.querySelector === 'function') {
            var link = cardOrRow.querySelector('a[href*="id="]');
            var fromHref = link ? parseItemIdFromHref(link.getAttribute('href')) : null;
            return fromHref;
        }

        // 3. Otherwise (main details page controls / chapter cards), use the active details page item ID
        return parseDetailsItemIdFromHash();
    }

    function installViewerPlaybackInterceptor() {
        if (document.__jfSharePlayClickGuardInstalled) {
            return;
        }
        document.__jfSharePlayClickGuardInstalled = true;

        document.addEventListener('click', function (event) {
            if (!activeViewerSession || expiredHandled || !isBrowseModeEnabled(activeViewerSession)) {
                return;
            }
            var target = event && event.target;
            var clickable = findPlayTriggerClickable(target);
            if (!clickable) {
                return;
            }

            var targetItemId = resolvePlayTriggerItemId(clickable);
            if (!isAllowedPlaybackTarget(activeViewerSession, targetItemId)) {
                if (typeof event.preventDefault === 'function') {
                    event.preventDefault();
                }
                if (typeof event.stopPropagation === 'function') {
                    event.stopPropagation();
                }
                if (typeof event.stopImmediatePropagation === 'function') {
                    event.stopImmediatePropagation();
                }
                showPlaybackBlockedModal();
            }
        }, true);

        document.addEventListener('keydown', function (event) {
            if (event && event.key === 'Escape' && document.getElementById(PLAYBACK_MODAL_ID)) {
                closePlaybackBlockedModal();
            }
        });
    }

    function handleBlockedResponse(isPlaybackBlocked) {
        if (!activeViewerSession || !activeViewerSession.itemId || expiredHandled) {
            return;
        }
        if (isBrowseModeEnabled(activeViewerSession)) {
            if (isPlaybackBlocked) {
                if (isVideoPlayerRoute()) {
                    stopAllActiveMedia();
                }
                showPlaybackBlockedModal();
            }
            return;
        }

        var curId = parseDetailsItemIdFromHash();
        if (curId && normalizeId(curId) !== normalizeId(activeViewerSession.itemId)) {
            window.location.hash = buildRootDetailsHash(activeViewerSession);
        }
    }

    function installExpirationNetworkHooks() {
        if (window.fetch && !window.fetch.__jfSharePlayWrapped) {
            var origFetch = window.fetch;
            var wrappedFetch = function () {
                return origFetch.apply(this, arguments).then(function (response) {
                    try {
                        if (response && response.status === 401
                            && response.headers
                            && response.headers.get(EXPIRED_HEADER) === 'true') {
                            showExpiredOverlay('此限時分享連結已過期或已被撤銷。');
                        } else if (response && response.status === 403
                            && response.headers
                            && response.headers.get(BLOCKED_HEADER) === 'true') {
                            var isPlaybackBlocked = response.headers.get(PLAYBACK_BLOCKED_HEADER) === 'true';
                            handleBlockedResponse(isPlaybackBlocked);
                        }
                    } catch (_) {
                        // Ignore
                    }
                    return response;
                });
            };
            wrappedFetch.__jfSharePlayWrapped = true;
            window.fetch = wrappedFetch;
        }

        if (window.XMLHttpRequest && !window.XMLHttpRequest.prototype.__jfSharePlayWrapped) {
            var origSend = window.XMLHttpRequest.prototype.send;
            window.XMLHttpRequest.prototype.send = function () {
                this.addEventListener('load', function () {
                    try {
                        if (this.status === 401 && this.getResponseHeader(EXPIRED_HEADER) === 'true') {
                            showExpiredOverlay('此限時分享連結已過期或已被撤銷。');
                        } else if (this.status === 403
                            && this.getResponseHeader(BLOCKED_HEADER) === 'true') {
                            var isPlaybackBlocked = this.getResponseHeader(PLAYBACK_BLOCKED_HEADER) === 'true';
                            handleBlockedResponse(isPlaybackBlocked);
                        }
                    } catch (_) {
                        // Ignore
                    }
                });
                return origSend.apply(this, arguments);
            };
            window.XMLHttpRequest.prototype.__jfSharePlayWrapped = true;
        }
    }

    // =========================================================================
    // Creator Mode (Authorized Logged-in Users)
    // =========================================================================

    function createShareSvgIcon() {
        var ns = 'http://www.w3.org/2000/svg';
        var svg = document.createElementNS(ns, 'svg');
        svg.setAttribute('viewBox', '0 0 24 24');
        svg.setAttribute('aria-hidden', 'true');
        var path = document.createElementNS(ns, 'path');
        path.setAttribute('fill', 'currentColor');
        path.setAttribute('d', 'M18 16.08c-.76 0-1.44.3-1.96.77L8.91 12.7c.05-.23.09-.46.09-.7s-.04-.47-.09-.7l7.05-4.11c.54.5 1.25.81 2.04.81 1.66 0 3-1.34 3-3s-1.34-3-3-3-3 1.34-3 3c0 .24.04.47.09.7L8.04 9.81C7.5 9.31 6.79 9 6 9c-1.66 0-3 1.34-3 3s1.34 3 3 3c.79 0 1.5-.31 2.04-.81l7.12 4.16c-.05.21-.08.43-.08.65 0 1.61 1.31 2.92 2.92 2.92 1.61 0 2.92-1.31 2.92-2.92s-1.31-2.92-2.92-2.92z');
        svg.appendChild(path);
        return svg;
    }

    function removeDetailShareButton() {
        var existing = document.getElementById(DETAIL_BTN_ID);
        if (existing && existing.parentNode) {
            existing.parentNode.removeChild(existing);
        }
    }

    function isVisibleElement(el) {
        if (!el || el.nodeType !== 1 || el.hidden) {
            return false;
        }
        if (el.classList && el.classList.contains('hide')) {
            return false;
        }
        if (typeof window.getComputedStyle === 'function') {
            var style = window.getComputedStyle(el);
            if (style && (style.display === 'none' || style.visibility === 'hidden')) {
                return false;
            }
        }
        return true;
    }

    function findVisibleDetailButtonsContainer() {
        var candidates = document.querySelectorAll('.mainDetailButtons, .detailButtons');
        for (var i = 0; i < candidates.length; i++) {
            var el = candidates[i];
            var page = el.closest ? el.closest('.page, [data-role="page"]') : null;
            if (page && !isVisibleElement(page)) {
                continue;
            }
            if (isVisibleElement(el)) {
                return el;
            }
        }
        return null;
    }

    function ensureCapabilities(entry, callback) {
        var key = normalizeId(entry.UserId) + ':' + entry.AccessToken;
        if (capabilitiesCache.key === key && capabilitiesCache.data) {
            callback(capabilitiesCache.data);
            return;
        }
        if (capabilitiesCache.inFlight || !nativeFetch) {
            return;
        }
        capabilitiesCache.inFlight = true;
        nativeFetch(buildApiUrl('/SharePlay/Capabilities'), {
            cache: 'no-store',
            headers: buildAuthHeaders(entry.AccessToken)
        })
            .then(function (res) { return res.ok ? res.json() : null; })
            .then(function (data) {
                capabilitiesCache.key = key;
                capabilitiesCache.data = data || { enabled: false, canCreate: false };
                capabilitiesCache.inFlight = false;
                callback(capabilitiesCache.data);
            })
            .catch(function () {
                capabilitiesCache.inFlight = false;
            });
    }

    function fetchItemShareInfo(itemId, entry, forceRefresh, callback) {
        var cacheKey = normalizeId(entry.UserId) + ':' + normalizeId(itemId);
        var cached = itemInfoCache[cacheKey];
        if (!forceRefresh && cached && (Date.now() - cached.at) < 15000) {
            callback(cached.data);
            return;
        }
        if (!nativeFetch) {
            return;
        }
        nativeFetch(buildApiUrl('/SharePlay/Items/' + encodeURIComponent(itemId) + '/Links'), {
            cache: 'no-store',
            headers: buildAuthHeaders(entry.AccessToken)
        })
            .then(function (res) { return res.ok ? res.json() : null; })
            .then(function (data) {
                if (data) {
                    itemInfoCache[cacheKey] = { at: Date.now(), data: data };
                    callback(data);
                }
            })
            .catch(function () {
                // Ignore
            });
    }

    function mountDetailShareButton(itemId, itemInfo, entry, caps) {
        var container = findVisibleDetailButtonsContainer();
        if (!container) {
            return;
        }
        var btn = document.getElementById(DETAIL_BTN_ID);
        if (!btn) {
            btn = document.createElement('button');
            btn.id = DETAIL_BTN_ID;
            btn.type = 'button';
            btn.className = 'button-flat detailButton emby-button jf-shareplay-detail-btn';
            btn.title = '建立限時分享連結';
            btn.setAttribute('aria-label', '建立限時分享連結');
            btn.appendChild(createShareSvgIcon());
            var label = document.createElement('span');
            label.textContent = '分享';
            btn.appendChild(label);
        }

        btn.setAttribute('data-item-id', itemId);
        btn.onclick = function (e) {
            e.preventDefault();
            e.stopPropagation();
            openShareModal(itemId, itemInfo, entry, caps);
        };

        if (btn.parentNode !== container) {
            container.appendChild(btn);
        }
    }

    function closeShareModal() {
        var existing = document.getElementById(MODAL_ID);
        if (existing && existing.parentNode) {
            existing.parentNode.removeChild(existing);
        }
    }

    function openShareModal(itemId, initialItemInfo, entry, caps) {
        closeShareModal();

        var maxHours = Math.max(1, Number(caps.maxExpirationHours) || 168);
        var defaultHours = Math.min(maxHours, Math.max(1, Number(caps.defaultExpirationHours) || 24));
        var selectedHours = defaultHours;
        var customMode = false;

        var overlay = document.createElement('div');
        overlay.id = MODAL_ID;
        overlay.className = 'jf-sp-modal-overlay';
        overlay.setAttribute('role', 'dialog');
        overlay.setAttribute('aria-modal', 'true');
        overlay.addEventListener('click', function (e) {
            if (e.target === overlay) {
                closeShareModal();
            }
        });

        var card = document.createElement('div');
        card.className = 'jf-sp-modal-card';

        var header = document.createElement('div');
        header.className = 'jf-sp-modal-header';

        var headerText = document.createElement('div');
        var title = document.createElement('h2');
        title.className = 'jf-sp-modal-title';
        title.textContent = '建立限時分享連結';

        var scopeKind = (initialItemInfo && initialItemInfo.scopeKind) || 'SingleItem';
        var displayName = (initialItemInfo && (initialItemInfo.displayTitle || initialItemInfo.itemName)) || '此影片';
        var scopeSummary = '';
        if (scopeKind === 'Series') {
            var sCount = Number(initialItemInfo && initialItemInfo.seasonCount) || 0;
            var eCount = Number(initialItemInfo && initialItemInfo.episodeCount) || 0;
            scopeSummary = '整部電視節目' + (sCount > 0 || eCount > 0 ? '（共 ' + sCount + ' 季・' + eCount + ' 集）' : '');
        } else if (scopeKind === 'Season') {
            var seasonEpCount = Number(initialItemInfo && initialItemInfo.episodeCount) || 0;
            scopeSummary = '整季' + (seasonEpCount > 0 ? '（共 ' + seasonEpCount + ' 集）' : '');
        }

        var subtitle = document.createElement('p');
        subtitle.className = 'jf-sp-modal-subtitle';
        subtitle.textContent = scopeSummary ? (displayName + ' · ' + scopeSummary) : displayName;

        headerText.appendChild(title);
        headerText.appendChild(subtitle);

        var closeBtn = document.createElement('button');
        closeBtn.type = 'button';
        closeBtn.className = 'jf-sp-close-btn';
        closeBtn.textContent = '×';
        closeBtn.setAttribute('aria-label', '關閉');
        closeBtn.addEventListener('click', closeShareModal);

        header.appendChild(headerText);
        header.appendChild(closeBtn);
        card.appendChild(header);

        // Form
        var form = document.createElement('form');

        // Presets
        var presetField = document.createElement('div');
        presetField.className = 'jf-sp-field';
        var presetLabel = document.createElement('label');
        presetLabel.className = 'jf-sp-label';
        presetLabel.textContent = '有效時間（最長 ' + maxHours + ' 小時）';
        presetField.appendChild(presetLabel);

        var presetsWrap = document.createElement('div');
        presetsWrap.className = 'jf-sp-presets';

        var presetDefs = [
            { label: '1 小時', hours: 1 },
            { label: '6 小時', hours: 6 },
            { label: '24 小時', hours: 24 },
            { label: '3 天', hours: 72 },
            { label: '7 天', hours: 168 }
        ].filter(function (p) { return p.hours <= maxHours; });
        presetDefs.push({ label: '自訂', hours: null });

        var customInputWrap = document.createElement('div');
        customInputWrap.style.marginTop = '8px';
        customInputWrap.style.display = 'none';
        var customHoursInput = document.createElement('input');
        customHoursInput.type = 'number';
        customHoursInput.min = '0.1';
        customHoursInput.max = String(maxHours);
        customHoursInput.step = 'any';
        customHoursInput.value = String(defaultHours);
        customHoursInput.className = 'jf-sp-input';
        customHoursInput.placeholder = '輸入有效小時數';
        customInputWrap.appendChild(customHoursInput);

        var presetButtons = [];
        presetDefs.forEach(function (def) {
            var pBtn = document.createElement('button');
            pBtn.type = 'button';
            pBtn.className = 'jf-sp-preset-btn';
            pBtn.textContent = def.label;
            if (def.hours === defaultHours) {
                pBtn.classList.add('active');
            }
            pBtn.addEventListener('click', function () {
                presetButtons.forEach(function (b) { b.classList.remove('active'); });
                pBtn.classList.add('active');
                if (def.hours === null) {
                    customMode = true;
                    customInputWrap.style.display = 'block';
                } else {
                    customMode = false;
                    selectedHours = def.hours;
                    customInputWrap.style.display = 'none';
                }
            });
            presetButtons.push(pBtn);
            presetsWrap.appendChild(pBtn);
        });

        presetField.appendChild(presetsWrap);
        presetField.appendChild(customInputWrap);
        form.appendChild(presetField);

        // Password & MaxViews row
        var row = document.createElement('div');
        row.className = 'jf-sp-row';

        var pwdField = document.createElement('div');
        pwdField.className = 'jf-sp-field';
        var pwdLabel = document.createElement('label');
        pwdLabel.className = 'jf-sp-label';
        pwdLabel.textContent = '觀看密碼（選填）';
        var pwdInput = document.createElement('input');
        pwdInput.type = 'password';
        pwdInput.className = 'jf-sp-input';
        pwdInput.placeholder = '留空表示無需密碼';
        pwdField.appendChild(pwdLabel);
        pwdField.appendChild(pwdInput);

        var viewsField = document.createElement('div');
        viewsField.className = 'jf-sp-field';
        var viewsLabel = document.createElement('label');
        viewsLabel.className = 'jf-sp-label';
        viewsLabel.textContent = '觀看次數上限（選填）';
        var viewsInput = document.createElement('input');
        viewsInput.type = 'number';
        viewsInput.min = '1';
        viewsInput.step = '1';
        viewsInput.className = 'jf-sp-input';
        viewsInput.placeholder = '留空表示不限次數';
        viewsField.appendChild(viewsLabel);
        viewsField.appendChild(viewsInput);

        row.appendChild(pwdField);
        row.appendChild(viewsField);
        form.appendChild(row);

        // Note
        var noteField = document.createElement('div');
        noteField.className = 'jf-sp-field';
        var noteLabel = document.createElement('label');
        noteLabel.className = 'jf-sp-label';
        noteLabel.textContent = '備註（選填）';
        var noteInput = document.createElement('input');
        noteInput.type = 'text';
        noteInput.maxLength = 120;
        noteInput.className = 'jf-sp-input';
        noteInput.placeholder = '例如：給朋友試看';
        noteField.appendChild(noteLabel);
        noteField.appendChild(noteInput);
        form.appendChild(noteField);

        var errorEl = document.createElement('div');
        errorEl.className = 'jf-sp-error';
        form.appendChild(errorEl);

        var actions = document.createElement('div');
        actions.className = 'jf-sp-actions';

        var cancelBtn = document.createElement('button');
        cancelBtn.type = 'button';
        cancelBtn.className = 'jf-sp-btn jf-sp-btn-secondary';
        cancelBtn.textContent = '取消';
        cancelBtn.addEventListener('click', closeShareModal);

        var createBtn = document.createElement('button');
        createBtn.type = 'submit';
        createBtn.className = 'jf-sp-btn jf-sp-btn-primary';
        createBtn.textContent = '產生分享連結';

        actions.appendChild(cancelBtn);
        actions.appendChild(createBtn);
        form.appendChild(actions);
        card.appendChild(form);

        // Result box
        var resultBox = document.createElement('div');
        resultBox.className = 'jf-sp-result-box';
        resultBox.style.display = 'none';
        var resultHint = document.createElement('div');
        resultHint.style.fontWeight = '600';
        resultHint.style.fontSize = '0.88rem';
        resultHint.textContent = '已建立分享連結（可直接貼給對方觀看）：';
        var resultRow = document.createElement('div');
        resultRow.className = 'jf-sp-result-url-row';
        var resultUrlInput = document.createElement('input');
        resultUrlInput.type = 'text';
        resultUrlInput.readOnly = true;
        resultUrlInput.className = 'jf-sp-result-url';
        var copyResultBtn = document.createElement('button');
        copyResultBtn.type = 'button';
        copyResultBtn.className = 'jf-sp-btn jf-sp-btn-primary jf-sp-btn-sm';
        copyResultBtn.textContent = '複製連結';
        copyResultBtn.addEventListener('click', function () {
            copyTextToClipboard(resultUrlInput.value).then(function () {
                copyResultBtn.textContent = '已複製!';
                window.setTimeout(function () { copyResultBtn.textContent = '複製連結'; }, 1800);
            });
        });
        resultRow.appendChild(resultUrlInput);
        resultRow.appendChild(copyResultBtn);
        resultBox.appendChild(resultHint);
        resultBox.appendChild(resultRow);
        card.appendChild(resultBox);

        // Existing links list
        var existingSection = document.createElement('div');
        existingSection.className = 'jf-sp-existing-section';
        var existingTitle = document.createElement('h3');
        existingTitle.className = 'jf-sp-existing-title';
        existingTitle.textContent = scopeKind === 'Series'
            ? '此節目的分享連結'
            : (scopeKind === 'Season' ? '此季的分享連結' : '此影片的分享連結');
        var existingList = document.createElement('div');
        existingList.className = 'jf-sp-link-list';
        existingSection.appendChild(existingTitle);
        existingSection.appendChild(existingList);
        card.appendChild(existingSection);

        function renderExistingLinks(links) {
            existingList.innerHTML = '';
            if (!links || links.length === 0) {
                var empty = document.createElement('div');
                empty.style.color = 'rgba(255,255,255,0.55)';
                empty.style.fontSize = '0.84rem';
                empty.textContent = '目前尚未建立分享連結。';
                existingList.appendChild(empty);
                return;
            }

            links.forEach(function (link) {
                var rowEl = document.createElement('div');
                rowEl.className = 'jf-sp-link-item';

                var meta = document.createElement('div');
                meta.className = 'jf-sp-link-meta';

                var top = document.createElement('div');
                top.className = 'jf-sp-link-meta-top';

                var badge = document.createElement('span');
                var isActive = link.status === 'Active';
                badge.className = 'jf-sp-status-tag ' + (isActive ? 'jf-sp-status-active' : 'jf-sp-status-inactive');
                badge.textContent = isActive ? '啟用中' : (link.status === 'Revoked' ? '已撤銷' : (link.status === 'ViewLimitReached' ? '已達上限' : '已過期'));
                top.appendChild(badge);

                if (link.scopeKind === 'Series' || link.scopeKind === 'Season') {
                    var scopeTag = document.createElement('span');
                    scopeTag.className = 'jf-sp-status-tag jf-sp-status-scope';
                    scopeTag.textContent = link.scopeKind === 'Series' ? '整部節目' : '整季';
                    top.appendChild(scopeTag);
                }

                if (link.hasPassword) {
                    var pwdTag = document.createElement('span');
                    pwdTag.className = 'jf-sp-status-tag jf-sp-status-inactive';
                    pwdTag.textContent = '密碼保護';
                    top.appendChild(pwdTag);
                }

                var viewsText = document.createElement('span');
                viewsText.style.color = 'rgba(255,255,255,0.72)';
                viewsText.textContent = '觀看：' + link.currentViews + ' / ' + (link.maxViews ? link.maxViews : '不限');
                top.appendChild(viewsText);

                var bottom = document.createElement('div');
                bottom.style.color = 'rgba(255,255,255,0.6)';
                var expStr = link.expiresAtUtc ? new Date(link.expiresAtUtc).toLocaleString() : '-';
                bottom.textContent = '到期：' + expStr + (link.note ? ' · ' + link.note : '');

                meta.appendChild(top);
                meta.appendChild(bottom);

                var ops = document.createElement('div');
                ops.className = 'jf-sp-link-ops';

                if (isActive) {
                    var cpBtn = document.createElement('button');
                    cpBtn.type = 'button';
                    cpBtn.className = 'jf-sp-btn jf-sp-btn-secondary jf-sp-btn-sm';
                    cpBtn.textContent = '複製';
                    cpBtn.addEventListener('click', function () {
                        copyTextToClipboard(link.shareUrl).then(function () {
                            cpBtn.textContent = '已複製';
                            window.setTimeout(function () { cpBtn.textContent = '複製'; }, 1500);
                        });
                    });
                    ops.appendChild(cpBtn);

                    var revBtn = document.createElement('button');
                    revBtn.type = 'button';
                    revBtn.className = 'jf-sp-btn jf-sp-btn-danger';
                    revBtn.textContent = '撤銷';
                    revBtn.addEventListener('click', function () {
                        revBtn.disabled = true;
                        nativeFetch(buildApiUrl('/SharePlay/Links/' + encodeURIComponent(link.id) + '/Revoke'), {
                            method: 'POST',
                            headers: buildAuthHeaders(entry.AccessToken)
                        }).then(function () {
                            fetchItemShareInfo(itemId, entry, true, function (fresh) {
                                renderExistingLinks(fresh.links || []);
                            });
                        }).catch(function () {
                            revBtn.disabled = false;
                        });
                    });
                    ops.appendChild(revBtn);
                }

                rowEl.appendChild(meta);
                rowEl.appendChild(ops);
                existingList.appendChild(rowEl);
            });
        }

        renderExistingLinks(initialItemInfo ? initialItemInfo.links : []);

        form.addEventListener('submit', function (e) {
            e.preventDefault();
            errorEl.textContent = '';

            var hours = customMode ? parseFloat(customHoursInput.value) : selectedHours;
            if (isNaN(hours) || hours <= 0) {
                errorEl.textContent = '請輸入有效的分享時數。';
                return;
            }

            var maxViewsVal = viewsInput.value ? parseInt(viewsInput.value, 10) : null;
            if (viewsInput.value && (isNaN(maxViewsVal) || maxViewsVal <= 0)) {
                errorEl.textContent = '觀看次數上限必須為大於 0 的整數。';
                return;
            }

            createBtn.disabled = true;
            var headers = buildAuthHeaders(entry.AccessToken);
            headers['Content-Type'] = 'application/json';

            nativeFetch(buildApiUrl('/SharePlay/Links'), {
                method: 'POST',
                headers: headers,
                body: JSON.stringify({
                    itemId: itemId,
                    expirationHours: hours,
                    password: pwdInput.value || null,
                    maxViews: maxViewsVal,
                    note: noteInput.value || null
                })
            })
                .then(function (res) {
                    return res.json().catch(function () { return {}; }).then(function (body) {
                        return { ok: res.ok, body: body };
                    });
                })
                .then(function (result) {
                    createBtn.disabled = false;
                    if (!result.ok || !result.body || !result.body.shareUrl) {
                        errorEl.textContent = (result.body && result.body.message) || '建立分享連結失敗。';
                        return;
                    }

                    resultUrlInput.value = result.body.shareUrl;
                    resultBox.style.display = 'block';
                    pwdInput.value = '';
                    noteInput.value = '';

                    fetchItemShareInfo(itemId, entry, true, function (fresh) {
                        renderExistingLinks(fresh.links || []);
                    });
                })
                .catch(function () {
                    createBtn.disabled = false;
                    errorEl.textContent = '網路錯誤，無法建立分享連結。';
                });
        });

        overlay.appendChild(card);
        (document.body || document.documentElement).appendChild(overlay);
    }

    function syncCreatorUi(entry) {
        clearViewerModeClasses();

        if (!entry || !entry.AccessToken || !entry.UserId || window.__JELLYFIN_GUEST_MODE__ === true) {
            removeDetailShareButton();
            return;
        }

        var itemId = parseDetailsItemIdFromHash();
        if (!itemId) {
            removeDetailShareButton();
            return;
        }

        ensureCapabilities(entry, function (caps) {
            if (!caps || !caps.enabled || !caps.canCreate) {
                removeDetailShareButton();
                return;
            }

            fetchItemShareInfo(itemId, entry, false, function (info) {
                var currentItemId = parseDetailsItemIdFromHash();
                if (!currentItemId || normalizeId(currentItemId) !== normalizeId(itemId)) {
                    return;
                }
                if (info && info.canCreate && info.shareable) {
                    mountDetailShareButton(itemId, info, entry, caps);
                } else {
                    removeDetailShareButton();
                }
            });
        });
    }

    function syncUi() {
        syncScheduled = false;
        var entry = getCurrentServerEntry();

        if (isShareViewerAccount(entry)) {
            activateViewerMode(entry);
            return;
        }

        syncCreatorUi(entry);
    }

    function scheduleSync() {
        if (syncScheduled) {
            return;
        }
        syncScheduled = true;
        window.setTimeout(syncUi, 60);
    }

    installExpirationNetworkHooks();
    installViewerPlaybackInterceptor();
    window.addEventListener('hashchange', scheduleSync);
    window.addEventListener('popstate', scheduleSync);

    if (typeof MutationObserver === 'function') {
        var observer = new MutationObserver(scheduleSync);
        var startObserver = function () {
            if (document.body) {
                observer.observe(document.body, { childList: true, subtree: true });
            }
            scheduleSync();
        };
        if (document.readyState === 'loading') {
            document.addEventListener('DOMContentLoaded', startObserver);
        } else {
            startObserver();
        }
    } else {
        scheduleSync();
    }
})();

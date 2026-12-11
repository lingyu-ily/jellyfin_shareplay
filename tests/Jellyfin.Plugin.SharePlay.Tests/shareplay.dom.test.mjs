import test from 'node:test';
import assert from 'node:assert/strict';
import fs from 'node:fs';
import path from 'node:path';
import vm from 'node:vm';

const scriptPath = path.resolve(
    path.dirname(new URL(import.meta.url).pathname.replace(/^\/([A-Za-z]:)/, '$1')),
    '../../src/Jellyfin.Plugin.SharePlay/Web/shareplay.js'
);
const scriptSource = fs.readFileSync(scriptPath, 'utf8');

function createFakeElement(tagName = 'div') {
    const attrs = new Map();
    const classes = new Set();
    const listeners = new Map();
    const el = {
        tagName: tagName.toUpperCase(),
        nodeType: 1,
        id: '',
        type: '',
        value: '',
        title: '',
        hidden: false,
        readOnly: false,
        disabled: false,
        style: {},
        children: [],
        parentNode: null,
        _textContent: '',
        get textContent() { return this._textContent; },
        set textContent(v) { this._textContent = String(v); },
        set innerHTML(v) {
            if (v === '') {
                this.children = [];
            }
        },
        get className() { return Array.from(classes).join(' '); },
        set className(v) {
            classes.clear();
            String(v || '').split(/\s+/).filter(Boolean).forEach((c) => classes.add(c));
        },
        classList: {
            add(...names) { names.forEach((n) => classes.add(n)); },
            remove(...names) { names.forEach((n) => classes.delete(n)); },
            contains(name) { return classes.has(name); },
            toggle(name, force) {
                if (force === true) { classes.add(name); return true; }
                if (force === false) { classes.delete(name); return false; }
                if (classes.has(name)) { classes.delete(name); return false; }
                classes.add(name); return true;
            }
        },
        setAttribute(k, v) { attrs.set(k, String(v)); },
        getAttribute(k) { return attrs.get(k) ?? null; },
        removeAttribute(k) { attrs.delete(k); },
        appendChild(child) {
            if (child.parentNode && child.parentNode.children) {
                child.parentNode.children = child.parentNode.children.filter((c) => c !== child);
            }
            child.parentNode = this;
            this.children.push(child);
            return child;
        },
        removeChild(child) {
            this.children = this.children.filter((c) => c !== child);
            child.parentNode = null;
            return child;
        },
        addEventListener(type, fn) {
            if (!listeners.has(type)) listeners.set(type, []);
            listeners.get(type).push(fn);
        },
        dispatch(type, event = {}) {
            event.preventDefault ??= () => {};
            event.stopPropagation ??= () => {};
            event.target ??= this;
            if (type === 'click' && typeof this.onclick === 'function') {
                this.onclick(event);
            }
            for (const fn of listeners.get(type) ?? []) {
                fn(event);
            }
        },
        matches(selectorList) {
            return selectorList.split(',').map((s) => s.trim()).filter(Boolean)
                .some((sel) => matchesSimpleSelector(this, sel));
        },
        closest(selectorList) {
            let cur = this;
            while (cur && cur.nodeType === 1) {
                if (cur.matches(selectorList)) {
                    return cur;
                }
                cur = cur.parentNode;
            }
            return null;
        },
        querySelector(selector) {
            return findAll(this, selector)[0] ?? null;
        },
        querySelectorAll(selector) {
            return findAll(this, selector);
        }
    };
    return el;
}

function matchesSimpleSelector(el, selector) {
    if (!el || el.nodeType !== 1) return false;
    // Support basic compound tag/class/id/attr selectors used in shareplay.js
    const attrContains = selector.match(/^([a-z0-9_-]*)\[([a-z0-9_-]+)\*="([^"]+)"\]$/i);
    if (attrContains) {
        const [, tag, attr, needle] = attrContains;
        if (tag && el.tagName.toLowerCase() !== tag.toLowerCase()) return false;
        const val = el.getAttribute(attr);
        return typeof val === 'string' && val.includes(needle);
    }
    const attrExact = selector.match(/^([a-z0-9_-]*)\[([a-z0-9_-]+)="([^"]+)"\]$/i);
    if (attrExact) {
        const [, tag, attr, expected] = attrExact;
        if (tag && el.tagName.toLowerCase() !== tag.toLowerCase()) return false;
        return el.getAttribute(attr) === expected;
    }
    const attrPresence = selector.match(/^([a-z0-9_-]*)\[([a-z0-9_-]+)\]$/i);
    if (attrPresence) {
        const [, tag, attr] = attrPresence;
        if (tag && el.tagName.toLowerCase() !== tag.toLowerCase()) return false;
        return el.getAttribute(attr) !== null;
    }
    if (selector.startsWith('#')) return el.id === selector.slice(1);
    if (selector.startsWith('.')) return el.classList.contains(selector.slice(1));
    return el.tagName.toLowerCase() === selector.toLowerCase();
}

function findAll(root, selectorList) {
    const selectors = selectorList.split(',').map((s) => s.trim()).filter(Boolean);
    const matches = [];
    const walk = (node) => {
        for (const child of node.children ?? []) {
            if (selectors.some((sel) => matchesSimpleSelector(child, sel))) {
                matches.push(child);
            }
            walk(child);
        }
    };
    walk(root);
    return matches;
}

function createStorage(initial = {}) {
    const map = new Map(Object.entries(initial));
    return {
        getItem(k) { return map.has(k) ? map.get(k) : null; },
        setItem(k, v) { map.set(k, String(v)); },
        removeItem(k) { map.delete(k); }
    };
}

function createSandbox({ hash, localStorageData = {}, sessionStorageData = {}, fetchImpl, allowBrowseOtherItems = false }) {
    const documentElement = createFakeElement('html');
    const body = createFakeElement('body');
    documentElement.appendChild(body);
    const windowListeners = new Map();
    const docListeners = new Map();

    const document = {
        readyState: 'complete',
        documentElement,
        body,
        createElement: (tag) => createFakeElement(tag),
        createElementNS: (_ns, tag) => createFakeElement(tag),
        getElementById: (id) => findAll(documentElement, '#' + id)[0] ?? null,
        querySelector: (sel) => findAll(documentElement, sel)[0] ?? null,
        querySelectorAll: (sel) => findAll(documentElement, sel),
        addEventListener(type, fn) {
            if (!docListeners.has(type)) docListeners.set(type, []);
            docListeners.get(type).push(fn);
        },
        dispatchEvent(type, event = {}) {
            event.defaultPrevented = false;
            event.preventDefault = () => { event.defaultPrevented = true; };
            event.stopPropagation = () => {};
            event.stopImmediatePropagation = () => {};
            for (const fn of docListeners.get(type) ?? []) fn(event);
            return event;
        }
    };

    const location = {
        origin: 'https://media.example.com',
        hash,
        assignedTo: null,
        reloaded: false,
        assign(url) { this.assignedTo = url; },
        reload() { this.reloaded = true; }
    };

    const windowObj = {
        document,
        location,
        localStorage: createStorage(localStorageData),
        sessionStorage: createStorage(sessionStorageData),
        URLSearchParams,
        fetch: fetchImpl,
        setTimeout: (fn, _ms) => { fn(); return 1; },
        setInterval: () => 1,
        clearInterval: () => {},
        getComputedStyle: () => ({ display: 'flex', visibility: 'visible' }),
        addEventListener(type, fn) {
            if (!windowListeners.has(type)) windowListeners.set(type, []);
            windowListeners.get(type).push(fn);
        },
        dispatchEvent(type) {
            for (const fn of windowListeners.get(type) ?? []) fn();
        },
        __JELLYFIN_SHAREPLAY_CONFIG__: {
            enabled: true,
            serverId: 'srv1',
            shareUserId: 'shareuser1111',
            baseUrl: '',
            allowBrowseOtherItems
        }
    };
    windowObj.window = windowObj;

    const sandbox = {
        window: windowObj,
        document,
        navigator: { clipboard: { writeText: async () => {} } },
        URLSearchParams,
        console,
        Date,
        setTimeout: windowObj.setTimeout,
        clearInterval: windowObj.clearInterval
    };

    vm.createContext(sandbox);
    return { sandbox, windowObj, document, body, location };
}

test('Creator mode mounts Share button on eligible detail page and creates share link via modal', async () => {
    const itemId = '11111111222233334444555566667777';
    let createdPayload = null;

    const { sandbox, body, document } = createSandbox({
        hash: `#/details?id=${itemId}&serverId=srv1`,
        localStorageData: {
            jellyfin_credentials: JSON.stringify({
                Servers: [{ Id: 'srv1', UserId: 'admin9999', AccessToken: 'admin-token' }]
            })
        },
        fetchImpl: async (url, init) => {
            if (url.endsWith('/SharePlay/Capabilities')) {
                return {
                    ok: true,
                    status: 200,
                    headers: { get: () => null },
                    json: async () => ({ enabled: true, canCreate: true, defaultExpirationHours: 24, maxExpirationHours: 168 })
                };
            }
            if (url.includes(`/SharePlay/Items/${itemId}/Links`)) {
                return {
                    ok: true,
                    status: 200,
                    headers: { get: () => null },
                    json: async () => ({ canCreate: true, shareable: true, itemName: 'Dune', links: [] })
                };
            }
            if (url.endsWith('/SharePlay/Links') && init?.method === 'POST') {
                createdPayload = JSON.parse(init.body);
                return {
                    ok: true,
                    status: 200,
                    headers: { get: () => null },
                    json: async () => ({
                        id: 'link-1',
                        code: 'AbCdEf123456',
                        shareUrl: 'https://media.example.com/SharePlay/s/AbCdEf123456',
                        status: 'Active',
                        currentViews: 0,
                        expiresAtUtc: new Date(Date.now() + 3600000).toISOString()
                    })
                };
            }
            throw new Error(`Unexpected fetch URL: ${url}`);
        }
    });

    const detailButtons = createFakeElement('div');
    detailButtons.className = 'mainDetailButtons';
    body.appendChild(detailButtons);

    vm.runInContext(scriptSource, sandbox);
    await new Promise((r) => setImmediate(r));
    await new Promise((r) => setImmediate(r));

    const shareBtn = document.getElementById('jf-shareplay-detail-btn');
    assert.ok(shareBtn, 'Expected Share button to be injected into .mainDetailButtons');

    // Open modal & submit
    shareBtn.dispatch('click');
    const modal = document.getElementById('jf-shareplay-modal-overlay');
    assert.ok(modal, 'Expected SharePlay modal to open');

    const form = modal.querySelector('form');
    form.dispatch('submit');
    await new Promise((r) => setImmediate(r));
    await new Promise((r) => setImmediate(r));

    assert.ok(createdPayload, 'Expected POST /SharePlay/Links to be called');
    assert.equal(createdPayload.itemId, itemId);
    assert.equal(createdPayload.expirationHours, 24);
});

test('Viewer mode locks route to allowed item and displays expiration overlay on 401 expired header', async () => {
    const allowedItemId = '11111111222233334444555566667777';
    const futureIso = new Date(Date.now() + 3600 * 1000).toISOString();

    const { sandbox, windowObj, document, location } = createSandbox({
        hash: '#/home.html',
        localStorageData: {
            jellyfin_credentials: JSON.stringify({
                Servers: [{ Id: 'srv1', UserId: 'shareuser1111', AccessToken: 'scoped-token' }]
            })
        },
        sessionStorageData: {
            jf_shareplay_active: JSON.stringify({
                shareCode: 'AbCdEf123456',
                itemId: allowedItemId,
                itemName: 'Dune',
                expiresAtUtc: futureIso,
                serverId: 'srv1',
                shareUserId: 'shareuser1111'
            })
        },
        fetchImpl: async (url) => {
            if (url.endsWith('/SharePlay/Public/SessionStatus')) {
                return {
                    ok: true,
                    status: 200,
                    headers: { get: () => null },
                    json: async () => ({
                        active: true,
                        shareCode: 'AbCdEf123456',
                        itemId: allowedItemId,
                        itemName: 'Dune',
                        expiresAtUtc: futureIso,
                        serverId: 'srv1',
                        shareUserId: 'shareuser1111'
                    })
                };
            }
            return {
                ok: false,
                status: 401,
                headers: { get: (h) => (h.toLowerCase() === 'x-jellyfin-shareplay-expired' ? 'true' : null) },
                json: async () => ({ error: 'ShareLinkExpired' })
            };
        }
    });

    vm.runInContext(scriptSource, sandbox);
    await new Promise((r) => setImmediate(r));

    assert.ok(document.documentElement.classList.contains('jf-shareplay-mode'));
    assert.equal(location.hash, `#/details?id=${allowedItemId}&serverId=srv1`);
    assert.ok(document.getElementById('jf-shareplay-viewer-banner'));

    // Simulate expired HLS segment response intercepted by wrapped window.fetch
    await windowObj.fetch('/Videos/1111/hls1/main/1.ts');
    assert.ok(document.getElementById('jf-shareplay-expired-overlay'), 'Expected expiration overlay after 401 expired response');
    assert.equal(windowObj.localStorage.getItem('jellyfin_credentials'), null);
});

test('Creator mode on Series page mounts Share button and shows series scope summary without scope switcher', async () => {
    const seriesId = 'aaaaaaaa111122223333444455556666';

    const { sandbox, body, document } = createSandbox({
        hash: `#/details?id=${seriesId}&serverId=srv1`,
        localStorageData: {
            jellyfin_credentials: JSON.stringify({
                Servers: [{ Id: 'srv1', UserId: 'admin9999', AccessToken: 'admin-token' }]
            })
        },
        fetchImpl: async (url) => {
            if (url.endsWith('/SharePlay/Capabilities')) {
                return {
                    ok: true,
                    status: 200,
                    headers: { get: () => null },
                    json: async () => ({ enabled: true, canCreate: true, defaultExpirationHours: 24, maxExpirationHours: 168 })
                };
            }
            if (url.includes(`/SharePlay/Items/${seriesId}/Links`)) {
                return {
                    ok: true,
                    status: 200,
                    headers: { get: () => null },
                    json: async () => ({
                        canCreate: true,
                        shareable: true,
                        itemName: 'Severance',
                        displayTitle: 'Severance',
                        itemType: 'Series',
                        scopeKind: 'Series',
                        seasonCount: 2,
                        episodeCount: 19,
                        links: []
                    })
                };
            }
            throw new Error(`Unexpected fetch URL: ${url}`);
        }
    });

    const detailButtons = createFakeElement('div');
    detailButtons.className = 'mainDetailButtons';
    body.appendChild(detailButtons);

    vm.runInContext(scriptSource, sandbox);
    await new Promise((r) => setImmediate(r));
    await new Promise((r) => setImmediate(r));

    const shareBtn = document.getElementById('jf-shareplay-detail-btn');
    assert.ok(shareBtn, 'Expected Share button on Series details page');

    shareBtn.dispatch('click');
    const modal = document.getElementById('jf-shareplay-modal-overlay');
    assert.ok(modal);

    const subtitle = modal.querySelector('.jf-sp-modal-subtitle');
    assert.ok(subtitle.textContent.includes('Severance'));
    assert.ok(subtitle.textContent.includes('整部電視節目'));
    assert.ok(subtitle.textContent.includes('2 季'));
    assert.ok(subtitle.textContent.includes('19 集'));

    const existingTitle = modal.querySelector('.jf-sp-existing-title');
    assert.equal(existingTitle.textContent, '此節目的分享連結');
});

test('Viewer mode for Series scope allows navigating Series -> Season -> Episode and blocks out-of-scope routes', async () => {
    const seriesId = 'aaaaaaaa111122223333444455556666';
    const seasonId = 'bbbbbbbb111122223333444455556666';
    const episodeId = 'cccccccc111122223333444455556666';
    const otherId = 'dddddddd111122223333444455556666';
    const futureIso = new Date(Date.now() + 3600 * 1000).toISOString();

    const { sandbox, windowObj, document, location } = createSandbox({
        hash: `#/details?id=${seriesId}&serverId=srv1`,
        localStorageData: {
            jellyfin_credentials: JSON.stringify({
                Servers: [{ Id: 'srv1', UserId: 'shareuser1111', AccessToken: 'scoped-series-token' }]
            })
        },
        sessionStorageData: {
            jf_shareplay_active: JSON.stringify({
                shareCode: 'SeriesCode12',
                itemId: seriesId,
                itemName: 'Severance',
                scopeKind: 'Series',
                allowedNavigationItemIds: [seriesId, seasonId, episodeId],
                expiresAtUtc: futureIso,
                serverId: 'srv1',
                shareUserId: 'shareuser1111'
            })
        },
        fetchImpl: async (url) => {
            if (url.endsWith('/SharePlay/Public/SessionStatus')) {
                return {
                    ok: true,
                    status: 200,
                    headers: { get: () => null },
                    json: async () => ({
                        active: true,
                        shareCode: 'SeriesCode12',
                        itemId: seriesId,
                        itemName: 'Severance',
                        scopeKind: 'Series',
                        allowedNavigationItemIds: [seriesId, seasonId, episodeId],
                        expiresAtUtc: futureIso,
                        serverId: 'srv1',
                        shareUserId: 'shareuser1111'
                    })
                };
            }
            return { ok: true, status: 200, headers: { get: () => null }, json: async () => ({}) };
        }
    });

    vm.runInContext(scriptSource, sandbox);
    await new Promise((r) => setImmediate(r));

    assert.ok(document.documentElement.classList.contains('jf-shareplay-scope-series'));
    assert.ok(document.documentElement.classList.contains('jf-shareplay-on-root'));
    const rootBtn = document.querySelector('.jf-sp-root-btn');
    assert.ok(rootBtn);
    assert.equal(rootBtn.style.display, 'none', 'Root back button should be hidden on root Series page');

    // Navigate to Season inside Series -> allowed, not on root, shows "返回節目"
    location.hash = `#/details?id=${seasonId}&serverId=srv1`;
    windowObj.dispatchEvent('hashchange');
    assert.equal(location.hash, `#/details?id=${seasonId}&serverId=srv1`);
    assert.ok(!document.documentElement.classList.contains('jf-shareplay-on-root'));
    assert.equal(rootBtn.style.display, '');
    assert.equal(rootBtn.textContent, '返回節目');

    // Navigate to Episode inside Series -> allowed
    location.hash = `#/details?id=${episodeId}&serverId=srv1`;
    windowObj.dispatchEvent('hashchange');
    assert.equal(location.hash, `#/details?id=${episodeId}&serverId=srv1`);

    // Click "返回節目" -> jumps back to Series root
    rootBtn.dispatch('click');
    assert.equal(location.hash, `#/details?id=${seriesId}&serverId=srv1`);

    // Navigate to an out-of-scope item -> forced back to Series root
    location.hash = `#/details?id=${otherId}&serverId=srv1`;
    windowObj.dispatchEvent('hashchange');
    assert.equal(location.hash, `#/details?id=${seriesId}&serverId=srv1`);
});

test('Viewer mode for Season scope redirects parent Series navigation back to Season root', async () => {
    const seriesId = 'aaaaaaaa111122223333444455556666';
    const seasonId = 'bbbbbbbb111122223333444455556666';
    const episodeId = 'cccccccc111122223333444455556666';
    const futureIso = new Date(Date.now() + 3600 * 1000).toISOString();

    const { sandbox, windowObj, document, location } = createSandbox({
        hash: `#/details?id=${episodeId}&serverId=srv1`,
        localStorageData: {
            jellyfin_credentials: JSON.stringify({
                Servers: [{ Id: 'srv1', UserId: 'shareuser1111', AccessToken: 'scoped-season-token' }]
            })
        },
        sessionStorageData: {
            jf_shareplay_active: JSON.stringify({
                shareCode: 'SeasonCode12',
                itemId: seasonId,
                itemName: 'Severance - Season 1',
                scopeKind: 'Season',
                allowedNavigationItemIds: [seasonId, episodeId],
                expiresAtUtc: futureIso,
                serverId: 'srv1',
                shareUserId: 'shareuser1111'
            })
        },
        fetchImpl: async (url) => {
            if (url.endsWith('/SharePlay/Public/SessionStatus')) {
                return {
                    ok: true,
                    status: 200,
                    headers: { get: () => null },
                    json: async () => ({
                        active: true,
                        shareCode: 'SeasonCode12',
                        itemId: seasonId,
                        itemName: 'Severance - Season 1',
                        scopeKind: 'Season',
                        allowedNavigationItemIds: [seasonId, episodeId],
                        expiresAtUtc: futureIso,
                        serverId: 'srv1',
                        shareUserId: 'shareuser1111'
                    })
                };
            }
            return { ok: true, status: 200, headers: { get: () => null }, json: async () => ({}) };
        }
    });

    vm.runInContext(scriptSource, sandbox);
    await new Promise((r) => setImmediate(r));

    assert.ok(document.documentElement.classList.contains('jf-shareplay-scope-season'));
    assert.equal(location.hash, `#/details?id=${episodeId}&serverId=srv1`);
    const rootBtn = document.querySelector('.jf-sp-root-btn');
    assert.equal(rootBtn.style.display, '');
    assert.equal(rootBtn.textContent, '返回本季');

    // Trying to navigate up to parent Series -> redirected back to Season root
    location.hash = `#/details?id=${seriesId}&serverId=srv1`;
    windowObj.dispatchEvent('hashchange');
    assert.equal(location.hash, `#/details?id=${seasonId}&serverId=srv1`);
});

test('Browse mode allows navigating Home/Libraries/Other items, hides banner in player, and redirects restricted admin routes', async () => {
    const sharedMovieId = '11111111222233334444555566667777';
    const otherMovieId = '99999999888877776666555544443333';
    const futureIso = new Date(Date.now() + 3600 * 1000).toISOString();

    const { sandbox, windowObj, document, location } = createSandbox({
        hash: `#/details?id=${sharedMovieId}&serverId=srv1`,
        allowBrowseOtherItems: true,
        localStorageData: {
            jellyfin_credentials: JSON.stringify({
                Servers: [{ Id: 'srv1', UserId: 'shareuser1111', AccessToken: 'browse-token' }]
            })
        },
        sessionStorageData: {
            jf_shareplay_active: JSON.stringify({
                shareCode: 'BrowseCode01',
                itemId: sharedMovieId,
                itemName: 'Dune',
                scopeKind: 'SingleItem',
                allowedNavigationItemIds: [sharedMovieId],
                allowedPlayableItemIds: [sharedMovieId],
                allowBrowseOtherItems: true,
                expiresAtUtc: futureIso,
                serverId: 'srv1',
                shareUserId: 'shareuser1111'
            })
        },
        fetchImpl: async (url) => {
            if (url.endsWith('/SharePlay/Public/SessionStatus')) {
                return {
                    ok: true,
                    status: 200,
                    headers: { get: () => null },
                    json: async () => ({
                        active: true,
                        shareCode: 'BrowseCode01',
                        itemId: sharedMovieId,
                        itemName: 'Dune',
                        scopeKind: 'SingleItem',
                        allowedNavigationItemIds: [sharedMovieId],
                        allowedPlayableItemIds: [sharedMovieId],
                        allowBrowseOtherItems: true,
                        expiresAtUtc: futureIso,
                        serverId: 'srv1',
                        shareUserId: 'shareuser1111'
                    })
                };
            }
            return { ok: true, status: 200, headers: { get: () => null }, json: async () => ({}) };
        }
    });

    vm.runInContext(scriptSource, sandbox);
    await new Promise((r) => setImmediate(r));

    assert.ok(document.documentElement.classList.contains('jf-shareplay-mode'));
    assert.ok(document.documentElement.classList.contains('jf-shareplay-browse'));
    assert.ok(document.documentElement.classList.contains('jf-shareplay-on-root'));
    const rootBtn = document.querySelector('.jf-sp-root-btn');
    assert.equal(rootBtn.style.display, 'none');

    // Navigate to Home -> stays on Home and shows "返回分享影片"
    location.hash = '#/home.html';
    windowObj.dispatchEvent('hashchange');
    assert.equal(location.hash, '#/home.html');
    assert.ok(!document.documentElement.classList.contains('jf-shareplay-on-root'));
    assert.equal(rootBtn.style.display, '');
    assert.equal(rootBtn.textContent, '返回分享影片');

    // Navigate to another Movie details page -> stays on other movie
    location.hash = `#/details?id=${otherMovieId}&serverId=srv1`;
    windowObj.dispatchEvent('hashchange');
    assert.equal(location.hash, `#/details?id=${otherMovieId}&serverId=srv1`);

    // Enter video player route -> adds jf-shareplay-in-player (CSS hides banner completely)
    location.hash = '#/video';
    windowObj.dispatchEvent('hashchange');
    assert.ok(document.documentElement.classList.contains('jf-shareplay-in-player'));

    // Exit video player -> removes jf-shareplay-in-player
    location.hash = '#/movies.html';
    windowObj.dispatchEvent('hashchange');
    assert.ok(!document.documentElement.classList.contains('jf-shareplay-in-player'));
    assert.equal(location.hash, '#/movies.html');

    // Restricted admin route -> redirected to #/home.html
    location.hash = '#/dashboard';
    windowObj.dispatchEvent('hashchange');
    assert.equal(location.hash, '#/home.html');
});

test('Browse mode intercepts Play on non-shared items, allows shared item Play, and supports modal return/login actions', async () => {
    const sharedMovieId = '11111111222233334444555566667777';
    const otherMovieId = '99999999888877776666555544443333';
    const futureIso = new Date(Date.now() + 3600 * 1000).toISOString();

    const { sandbox, windowObj, document, body, location } = createSandbox({
        hash: `#/details?id=${sharedMovieId}&serverId=srv1`,
        allowBrowseOtherItems: true,
        localStorageData: {
            jellyfin_credentials: JSON.stringify({
                Servers: [{ Id: 'srv1', UserId: 'shareuser1111', AccessToken: 'browse-token' }]
            })
        },
        sessionStorageData: {
            jf_shareplay_active: JSON.stringify({
                shareCode: 'BrowseCode02',
                itemId: sharedMovieId,
                itemName: 'Spirited Away',
                scopeKind: 'SingleItem',
                allowedNavigationItemIds: [sharedMovieId],
                allowedPlayableItemIds: [sharedMovieId],
                allowBrowseOtherItems: true,
                expiresAtUtc: futureIso,
                serverId: 'srv1',
                shareUserId: 'shareuser1111'
            })
        },
        fetchImpl: async (url) => {
            if (url.endsWith('/SharePlay/Public/SessionStatus')) {
                return {
                    ok: true,
                    status: 200,
                    headers: { get: () => null },
                    json: async () => ({
                        active: true,
                        shareCode: 'BrowseCode02',
                        itemId: sharedMovieId,
                        itemName: 'Spirited Away',
                        scopeKind: 'SingleItem',
                        allowedNavigationItemIds: [sharedMovieId],
                        allowedPlayableItemIds: [sharedMovieId],
                        allowBrowseOtherItems: true,
                        expiresAtUtc: futureIso,
                        serverId: 'srv1',
                        shareUserId: 'shareuser1111'
                    })
                };
            }
            return {
                ok: false,
                status: 403,
                headers: {
                    get: (h) => {
                        const lower = h.toLowerCase();
                        if (lower === 'x-jellyfin-shareplay-blocked') return 'true';
                        if (lower === 'x-jellyfin-shareplay-playback-blocked') return 'true';
                        return null;
                    }
                },
                json: async () => ({ error: 'SharePlaybackScopeForbidden' })
            };
        }
    });

    // Main play button on current details page
    const mainButtons = createFakeElement('div');
    mainButtons.className = 'mainDetailButtons';
    const mainPlayBtn = createFakeElement('button');
    mainPlayBtn.className = 'btnPlay';
    mainPlayBtn.setAttribute('data-action', 'play');
    mainButtons.appendChild(mainPlayBtn);
    body.appendChild(mainButtons);

    // Similar movie card inside details page (foreign item)
    const similarCard = createFakeElement('div');
    similarCard.className = 'card';
    similarCard.setAttribute('data-id', otherMovieId);
    const similarPlayBtn = createFakeElement('button');
    similarPlayBtn.className = 'cardOverlayFab-primary';
    similarPlayBtn.setAttribute('data-action', 'play');
    similarCard.appendChild(similarPlayBtn);
    body.appendChild(similarCard);

    vm.runInContext(scriptSource, sandbox);
    await new Promise((r) => setImmediate(r));

    // 1. Clicking Play on the shared movie itself -> NOT intercepted
    const allowedClick = document.dispatchEvent('click', { target: mainPlayBtn });
    assert.equal(allowedClick.defaultPrevented, false);
    assert.equal(document.getElementById('jf-shareplay-playback-modal'), null);

    // 2. Clicking Play on a foreign similar card -> intercepted & opens modal
    const foreignCardClick = document.dispatchEvent('click', { target: similarPlayBtn });
    assert.equal(foreignCardClick.defaultPrevented, true);
    const modal = document.getElementById('jf-shareplay-playback-modal');
    assert.ok(modal, 'Expected playback blocked modal to appear for foreign card');
    assert.ok(modal.querySelector('.jf-sp-playback-modal-msg').textContent.includes('Spirited Away'));

    // Close modal
    modal.querySelector('.jf-sp-playback-close-btn').dispatch('click');
    assert.equal(document.getElementById('jf-shareplay-playback-modal'), null);

    // 3. Navigate to foreign movie details page and click main Play -> intercepted
    location.hash = `#/details?id=${otherMovieId}&serverId=srv1`;
    windowObj.dispatchEvent('hashchange');
    const foreignMainClick = document.dispatchEvent('click', { target: mainPlayBtn });
    assert.equal(foreignMainClick.defaultPrevented, true);
    const modal2 = document.getElementById('jf-shareplay-playback-modal');
    assert.ok(modal2);

    // Click "回到分享影片" -> closes modal and jumps back to shared movie
    modal2.querySelector('.jf-sp-playback-return-btn').dispatch('click');
    assert.equal(document.getElementById('jf-shareplay-playback-modal'), null);
    assert.equal(location.hash, `#/details?id=${sharedMovieId}&serverId=srv1`);

    // 4. Backend 403 PlaybackBlockedHeader triggers modal without kicking user off foreign page
    location.hash = `#/details?id=${otherMovieId}&serverId=srv1`;
    windowObj.dispatchEvent('hashchange');
    await windowObj.fetch(`/Items/${otherMovieId}/PlaybackInfo`, { method: 'POST' });
    const modal3 = document.getElementById('jf-shareplay-playback-modal');
    assert.ok(modal3, 'Expected backend 403 playback-blocked header to open modal');
    assert.equal(location.hash, `#/details?id=${otherMovieId}&serverId=srv1`);

    // 5. Click "前往登入" -> sets jf_guest_explicit_login, clears credentials, redirects to native login
    modal3.querySelector('.jf-sp-playback-login-btn').dispatch('click');
    assert.equal(windowObj.sessionStorage.getItem('jf_guest_explicit_login'), '1');
    assert.equal(windowObj.localStorage.getItem('jellyfin_credentials'), null);
    assert.equal(location.hash, '#/login.html?serverid=srv1');
    assert.equal(location.reloaded, true);
    assert.equal(document.getElementById('jf-shareplay-viewer-banner'), null);
});

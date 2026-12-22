document.addEventListener('gesturestart', event => event.preventDefault(), { passive: false });
document.addEventListener('gesturechange', event => event.preventDefault(), { passive: false });
document.addEventListener('gestureend', event => event.preventDefault(), { passive: false });
function isTrustedLocalHostname(hostname) {
    const name = String(hostname || '').toLowerCase();
    if (name === 'localhost' || name === '127.0.0.1' || name === '[::1]') return true;
    const ipv4 = name.match(/^(\d{1,3})\.(\d{1,3})\.(\d{1,3})\.(\d{1,3})$/);
    if (ipv4) {
        const octets = ipv4.slice(1).map(Number);
        if (octets.some(octet => octet > 255)) return false;
        return octets[0] === 10
            || octets[0] === 127
            || (octets[0] === 172 && octets[1] >= 16 && octets[1] <= 31)
            || (octets[0] === 192 && octets[1] === 168)
            || (octets[0] === 169 && octets[1] === 254);
    }
    return /^\[?(fc|fd)[0-9a-f:]*\]?$/i.test(name)
        || /^\[?fe[89ab][0-9a-f:]*\]?$/i.test(name);
}

function resolveRelayOrigin() {
    const url = new URL(window.RC_RELAY_ORIGIN || location.origin, location.href);
    if (!['http:', 'https:'].includes(url.protocol) || url.username || url.password
        || url.pathname !== '/' || url.search || url.hash
        || (url.protocol !== 'https:' && !isTrustedLocalHostname(url.hostname))) {
        throw new Error('The relay must use HTTPS, or HTTP on localhost/private LAN addresses.');
    }
    return url.origin;
}

function createBrowserToken() {
    const bytes = crypto.getRandomValues(new Uint8Array(32));
    return Array.from(bytes, value => value.toString(16).padStart(2, '0')).join('');
}

const relayOrigin = resolveRelayOrigin();
const browserToken = createBrowserToken();
const socket = io(relayOrigin, { auth: { browser_token: browserToken }, withCredentials: false });
const opaqueClientModule = import('/static/vendor/opaque-1.1.0.js');
const OPAQUE_KEY_STRETCHING = { 'argon2id-custom': { iterations: 3, memory: 65536, parallelism: 4 } };

async function apiFetch(path, options = {}) {
    const url = new URL(path, relayOrigin);
    const method = (options.method || 'GET').toUpperCase();
    let body = options.body;
    if (method === 'POST' && typeof body === 'string') {
        const payload = JSON.parse(body);
        if (!payload || typeof payload !== 'object' || Array.isArray(payload)) {
            throw new TypeError('Relay API requests must use a JSON object.');
        }
        payload.browser_token = browserToken;
        body = JSON.stringify(payload);
    }
    return fetch(url.href, { ...options, body, credentials: 'omit' });
}

function decodeBase64Url(value) {
    const encoded = value.replace(/-/g, '+').replace(/_/g, '/');
    const binary = atob(encoded + '='.repeat((4 - encoded.length % 4) % 4));
    return Uint8Array.from(binary, character => character.charCodeAt(0));
}

function parseInvitation(value) {
    let token = String(value || '').trim();
    if (/^https?:\/\//i.test(token)) {
        const url = new URL(token);
        token = new URLSearchParams(url.hash.slice(1)).get('invite') || '';
    } else if (token.startsWith('#')) {
        token = new URLSearchParams(token.slice(1)).get('invite') || '';
    }
    if (!/^[A-Za-z0-9_-]{1,4096}$/.test(token)) {
        throw new Error('Enter a complete invitation link or code.');
    }
    let invitation;
    try {
        invitation = JSON.parse(new TextDecoder().decode(decodeBase64Url(token)));
    } catch {
        throw new Error('This invitation link or code is not valid.');
    }
    if (!invitation || invitation.version !== 1
        || typeof invitation.relayOrigin !== 'string'
        || typeof invitation.hostId !== 'string' || !/^[A-Za-z0-9._-]{1,128}$/.test(invitation.hostId)
        || typeof invitation.invitationId !== 'string' || !/^[A-Za-z0-9_-]{1,128}$/.test(invitation.invitationId)
        || typeof invitation.code !== 'string' || !/^[A-Za-z0-9_-]{43}$/.test(invitation.code)
        || typeof invitation.serverPublicKey !== 'string' || !/^[A-Za-z0-9_-]{43}$/.test(invitation.serverPublicKey)) {
        throw new Error('This invitation is incomplete or malformed.');
    }
    let invitationRelay;
    try {
        invitationRelay = new URL(invitation.relayOrigin);
    } catch {
        throw new Error('The invitation contains an invalid relay address.');
    }
    if (invitationRelay.origin !== relayOrigin || invitationRelay.pathname !== '/'
        || invitationRelay.search || invitationRelay.hash || invitationRelay.username || invitationRelay.password) {
        throw new Error('This invitation belongs to a different relay than this client.');
    }
    return { ...invitation, requireOwnerApproval: invitation.requireOwnerApproval !== false, token };
}

async function resolveInvitationInput(value) {
    const input = String(value || '').trim();
    if (!/^[0-9]{12}$/.test(input)) return parseInvitation(input);
    const response = await apiFetch(`/api/relay/lookup/${input}`);
    const result = await response.json();
    if (!response.ok) throw new Error(result.error || 'Could not find an online PC with this ID.');
    if (result.relay_code !== input
        || typeof result.host_id !== 'string' || !/^[A-Za-z0-9._-]{1,128}$/.test(result.host_id)
        || typeof result.server_public_key !== 'string' || !/^[A-Za-z0-9_-]{43}$/.test(result.server_public_key)) {
        throw new Error('The relay returned invalid PC information.');
    }
    return {
        version: 1,
        relayOrigin,
        relayCode: input,
        hostId: result.host_id,
        hostName: typeof result.host_name === 'string' ? result.host_name : result.host_id,
        invitationId: input,
        code: input,
        serverPublicKey: result.server_public_key,
        requireOwnerApproval: true,
    };
}

function bytesToBase64Url(bytes) {
    let value = '';
    for (const byte of bytes) value += String.fromCharCode(byte);
    return btoa(value).replace(/\+/g, '-').replace(/\//g, '_').replace(/=+$/, '');
}

function base64UrlToBytes(value) {
    const padded = value.replace(/-/g, '+').replace(/_/g, '/') + '='.repeat((4 - value.length % 4) % 4);
    const binary = atob(padded);
    return Uint8Array.from(binary, character => character.charCodeAt(0));
}

async function deriveAccountKeys(password, kdfSalt) {
    if (typeof password !== 'string' || password.length < 12) {
        throw new Error('Use an account password of at least 12 characters.');
    }
    const salt = typeof kdfSalt === 'string' ? base64UrlToBytes(kdfSalt) : crypto.getRandomValues(new Uint8Array(16));
    const keyMaterial = await crypto.subtle.importKey(
        'raw', new TextEncoder().encode(password), 'PBKDF2', false, ['deriveBits']);
    const derived = new Uint8Array(await crypto.subtle.deriveBits({
        name: 'PBKDF2', salt, iterations: 310000, hash: 'SHA-256',
    }, keyMaterial, 512));
    const verifier = Array.from(derived.slice(32), byte => byte.toString(16).padStart(2, '0')).join('');
    const aesKey = await crypto.subtle.importKey('raw', derived.slice(0, 32), 'AES-GCM', false, ['encrypt', 'decrypt']);
    return { aesKey, verifier, kdfSalt: bytesToBase64Url(salt) };
}

function openAccountKeyDatabase() {
    if (!window.indexedDB) throw new Error('This browser cannot remember encrypted cloud PCs.');
    return new Promise((resolve, reject) => {
        const request = indexedDB.open('remoteControl.accountKeys.v1', 1);
        request.onupgradeneeded = () => {
            if (!request.result.objectStoreNames.contains('keys')) request.result.createObjectStore('keys');
        };
        request.onsuccess = () => resolve(request.result);
        request.onerror = () => reject(request.error || new Error('Could not open saved account keys.'));
    });
}

async function storeAccountMasterKey(token, key) {
    const database = await openAccountKeyDatabase();
    return new Promise((resolve, reject) => {
        const transaction = database.transaction('keys', 'readwrite');
        transaction.objectStore('keys').put(key, token);
        transaction.oncomplete = () => {
            database.close();
            resolve();
        };
        transaction.onerror = () => {
            database.close();
            reject(transaction.error || new Error('Could not remember the cloud encryption key.'));
        };
        transaction.onabort = () => {
            database.close();
            reject(transaction.error || new Error('Could not remember the cloud encryption key.'));
        };
    });
}

async function loadAccountMasterKey(token) {
    const database = await openAccountKeyDatabase();
    return new Promise((resolve, reject) => {
        const transaction = database.transaction('keys', 'readonly');
        const request = transaction.objectStore('keys').get(token);
        request.onsuccess = () => resolve(request.result || null);
        transaction.oncomplete = () => database.close();
        transaction.onerror = () => {
            database.close();
            reject(transaction.error || new Error('Could not read the saved cloud encryption key.'));
        };
        transaction.onabort = () => {
            database.close();
            reject(transaction.error || new Error('Could not read the saved cloud encryption key.'));
        };
    });
}

async function removeAccountMasterKey(token) {
    if (!token || !window.indexedDB) return;
    const database = await openAccountKeyDatabase();
    return new Promise((resolve, reject) => {
        const transaction = database.transaction('keys', 'readwrite');
        transaction.objectStore('keys').delete(token);
        transaction.oncomplete = () => {
            database.close();
            resolve();
        };
        transaction.onerror = () => {
            database.close();
            reject(transaction.error || new Error('Could not remove the saved cloud encryption key.'));
        };
        transaction.onabort = () => {
            database.close();
            reject(transaction.error || new Error('Could not remove the saved cloud encryption key.'));
        };
    });
}

async function rememberAccountMasterKey(token, key) {
    try {
        await storeAccountMasterKey(token, key);
        return true;
    } catch (error) {
        const status = document.getElementById('accountStatus');
        if (status) status.textContent = `Signed in, but this browser could not remember the cloud key: ${error.message}`;
        return false;
    }
}

async function encryptInvitationToken(token) {
    if (!accountMasterKey) throw new Error('Sign in again to decrypt cloud invitations.');
    const nonce = crypto.getRandomValues(new Uint8Array(12));
    const ciphertext = await crypto.subtle.encrypt(
        { name: 'AES-GCM', iv: nonce }, accountMasterKey, new TextEncoder().encode(token));
    return { ciphertext: bytesToBase64Url(new Uint8Array(ciphertext)), nonce: bytesToBase64Url(nonce) };
}

async function decryptInvitationToken(ciphertext, nonce) {
    if (!accountMasterKey) throw new Error('Sign in again to decrypt cloud invitations.');
    const plaintext = await crypto.subtle.decrypt(
        { name: 'AES-GCM', iv: base64UrlToBytes(nonce) },
        accountMasterKey, base64UrlToBytes(ciphertext));
    return new TextDecoder().decode(plaintext);
}

function accountHeaders() {
    return accountToken ? { Authorization: `Bearer ${accountToken}` } : {};
}

function clearAccountSessionStorage() {
    localStorage.removeItem(ACCOUNT_TOKEN_KEY);
    localStorage.removeItem(ACCOUNT_UID_KEY);
}

function renderAccountProgress() {
    const operation = accountProgressOperations[accountProgressOperations.length - 1];
    const message = operation?.message || '';
    const progress = document.getElementById('accountProgress');
    const text = document.getElementById('accountProgressText');
    const accountButton = document.getElementById('accountButton');
    const buttonIcon = document.getElementById('accountButtonIcon');
    const buttonSpinner = document.getElementById('accountButtonSpinner');
    const buttonText = document.getElementById('accountButtonText');
    const buttonProgress = document.getElementById('accountButtonProgress');
    if (progress) {
        progress.hidden = !message;
        progress.setAttribute('aria-busy', message ? 'true' : 'false');
    }
    if (text) text.textContent = message;
    if (accountButton) {
        accountButton.setAttribute('aria-busy', message ? 'true' : 'false');
        accountButton.title = message;
    }
    if (buttonIcon) buttonIcon.hidden = Boolean(message);
    if (buttonSpinner) buttonSpinner.hidden = !message;
    if (buttonText) buttonText.hidden = Boolean(message);
    if (buttonProgress) {
        buttonProgress.hidden = !message;
        buttonProgress.textContent = message;
    }
}

function beginAccountProgress(message) {
    const operation = { id: ++accountProgressOperationId, message };
    accountProgressOperations.push(operation);
    renderAccountProgress();
    let finished = false;
    return () => {
        if (finished) return;
        finished = true;
        accountProgressOperations = accountProgressOperations.filter(item => item.id !== operation.id);
        renderAccountProgress();
    };
}

function beginAccountAction(message) {
    if (accountActionInProgress) return null;
    accountActionInProgress = true;
    for (const id of [
        'accountLoginButton', 'accountRegisterButton', 'accountRevokeButton',
        'accountLogoutButton', 'accountDeleteButton',
    ]) {
        const button = document.getElementById(id);
        if (button) button.disabled = true;
    }
    const status = document.getElementById('accountStatus');
    if (status) status.textContent = '';
    const finishProgress = beginAccountProgress(message);
    return () => {
        accountActionInProgress = false;
        for (const id of [
            'accountLoginButton', 'accountRegisterButton', 'accountRevokeButton',
            'accountLogoutButton', 'accountDeleteButton',
        ]) {
            const button = document.getElementById(id);
            if (button) button.disabled = false;
        }
        finishProgress();
    };
}

function refreshAccountAfterAuth(account, successMessage) {
    const status = document.getElementById('accountStatus');
    if (status) status.textContent = successMessage;
    accountBackgroundRefresh = accountRefresh(account).then(refreshed => {
        if (refreshed && status) status.textContent = successMessage;
    }).catch(error => {
        if (status) status.textContent = error.message || 'Signed in, but could not load saved PCs.';
    });
    return accountBackgroundRefresh;
}

async function accountRegister() {
    const email = document.getElementById('accountEmail')?.value.trim().toLowerCase();
    const password = document.getElementById('accountPassword')?.value || '';
    const status = document.getElementById('accountStatus');
    const finishAction = beginAccountAction('Creating account...');
    if (!finishAction) return;
    try {
        const keys = await deriveAccountKeys(password);
        const response = await apiFetch('/api/account/register', {
            method: 'POST',
            headers: { 'Content-Type': 'application/json' },
            body: JSON.stringify({
                email, kdf_salt: keys.kdfSalt, password_verifier: keys.verifier,
            }),
        });
        const result = await response.json();
        if (!response.ok) throw new Error(result.error || 'Could not create the account.');
        accountToken = result.account_token;
        accountUid = result.account?.id || accountToken;
        accountMasterKey = keys.aesKey;
        localStorage.setItem(ACCOUNT_TOKEN_KEY, accountToken);
        localStorage.setItem(ACCOUNT_UID_KEY, accountUid);
        await rememberAccountMasterKey(accountUid, accountMasterKey);
        refreshAccountAfterAuth(result.account, 'Account created.');
    } catch (error) {
        if (status) status.textContent = error.message || 'Could not create the account.';
    } finally {
        finishAction();
    }
}

async function accountLogin() {
    const email = document.getElementById('accountEmail')?.value.trim().toLowerCase();
    const password = document.getElementById('accountPassword')?.value || '';
    const status = document.getElementById('accountStatus');
    const finishAction = beginAccountAction('Signing in...');
    if (!finishAction) return;
    try {
        const saltResponse = await apiFetch(`/api/account/kdf-salt?email=${encodeURIComponent(email)}`);
        const saltResult = await saltResponse.json();
        if (!saltResponse.ok) throw new Error(saltResult.error || 'Invalid email or password.');
        const keys = await deriveAccountKeys(password, saltResult.kdf_salt);
        const response = await apiFetch('/api/account/login', {
            method: 'POST',
            headers: { 'Content-Type': 'application/json' },
            body: JSON.stringify({ email, password_verifier: keys.verifier }),
        });
        const result = await response.json();
        if (!response.ok) throw new Error(result.error || 'Could not sign in.');
        accountToken = result.account_token;
        accountUid = result.account?.id || accountToken;
        accountMasterKey = keys.aesKey;
        localStorage.setItem(ACCOUNT_TOKEN_KEY, accountToken);
        localStorage.setItem(ACCOUNT_UID_KEY, accountUid);
        await rememberAccountMasterKey(accountUid, accountMasterKey);
        refreshAccountAfterAuth(result.account, 'Signed in.');
    } catch (error) {
        if (status) status.textContent = error.message || 'Could not sign in.';
    } finally {
        finishAction();
    }
}

async function accountLogout() {
    const finishAction = beginAccountAction('Signing out...');
    if (!finishAction) return;
    const token = accountToken || localStorage.getItem(ACCOUNT_TOKEN_KEY) || '';
    const keyId = accountUid || localStorage.getItem(ACCOUNT_UID_KEY) || token;
    let logoutError = null;
    try {
        try {
            await apiFetch('/api/account/logout', {
                method: 'POST',
                headers: { 'Content-Type': 'application/json', ...accountHeaders() },
                body: '{}',
            });
        } catch (error) {
            logoutError = error;
        }
        accountToken = '';
        accountUid = '';
        accountMasterKey = null;
        clearAccountSessionStorage();
        try {
            await removeAccountMasterKey(keyId);
            if (token && token !== keyId) await removeAccountMasterKey(token);
        } catch (error) {
            const status = document.getElementById('accountStatus');
            if (status) status.textContent = `Signed out, but could not remove this device's saved key: ${error.message}`;
        }
        await accountRefresh();
        if (logoutError) {
            const status = document.getElementById('accountStatus');
            if (status) status.textContent =
                `Signed out on this device, but the server session could not be revoked: ${logoutError.message}`;
        }
    } finally {
        finishAction();
    }
}

async function accountRevokeSessions() {
    const finishAction = beginAccountAction('Revoking other sessions...');
    if (!finishAction) return;
    const status = document.getElementById('accountStatus');
    try {
        const response = await apiFetch('/api/account/sessions/revoke', {
            method: 'POST',
            headers: { 'Content-Type': 'application/json', ...accountHeaders() },
            body: '{}',
        });
        const result = await response.json();
        if (!response.ok) throw new Error(result.error || 'Could not revoke sessions.');
        if (status) status.textContent = 'Other account sessions revoked.';
    } catch (error) {
        if (status) status.textContent = error.message || 'Could not revoke sessions.';
    } finally {
        finishAction();
    }
}

async function accountDelete() {
    const password = document.getElementById('accountDeletePassword')?.value || '';
    const status = document.getElementById('accountStatus');
    if (!window.confirm('Delete this account and all saved cloud PCs? This cannot be undone.')) return;
    const finishAction = beginAccountAction('Deleting account...');
    if (!finishAction) return;
    try {
        const meResponse = await apiFetch('/api/account/me', { headers: accountHeaders() });
        const me = await meResponse.json();
        if (!meResponse.ok) throw new Error(me.error || 'Could not verify the account.');
        const keys = await deriveAccountKeys(password, me.account.kdf_salt);
        const token = accountToken;
        const options = {
            method: 'DELETE',
            headers: { 'Content-Type': 'application/json', ...accountHeaders() },
            body: JSON.stringify({ password_verifier: keys.verifier }),
        };
        const keyId = accountUid || localStorage.getItem(ACCOUNT_UID_KEY) || token;
        const response = await apiFetch('/api/account', options);
        const result = await response.json();
        if (!response.ok) throw new Error(result.error || 'Could not delete the account.');
        accountToken = '';
        accountUid = '';
        accountMasterKey = null;
        clearAccountSessionStorage();
        await removeAccountMasterKey(keyId);
        if (token && token !== keyId) await removeAccountMasterKey(token);
        await accountRefresh();
        if (status) status.textContent = 'Account deleted.';
    } catch (error) {
        if (status) status.textContent = error.message || 'Could not delete the account.';
    } finally {
        finishAction();
    }
}

function accountRefresh(knownAccount = null) {
    if (accountRefreshPromise) {
        if (!knownAccount) return accountRefreshPromise;
        return accountRefreshPromise.then(
            () => accountRefresh(knownAccount),
            () => accountRefresh(knownAccount),
        );
    }
    const finishProgress = beginAccountProgress(
        knownAccount ? 'Syncing saved PCs...' : 'Checking account...');
    const promise = refreshAccountState(knownAccount).finally(() => {
        finishProgress();
        if (accountRefreshPromise === promise) accountRefreshPromise = null;
    });
    accountRefreshPromise = promise;
    return promise;
}

async function refreshAccountState(knownAccount) {
    const loggedOut = document.getElementById('accountLoggedOut');
    const loggedIn = document.getElementById('accountLoggedIn');
    const buttonText = document.getElementById('accountButtonText');
    const emailDisplay = document.getElementById('accountEmailDisplay');
    if (!accountToken) accountToken = localStorage.getItem(ACCOUNT_TOKEN_KEY) || '';
    if (!accountUid) accountUid = localStorage.getItem(ACCOUNT_UID_KEY) || '';
    if (!accountToken) {
        if (loggedOut) loggedOut.hidden = false;
        if (loggedIn) loggedIn.hidden = true;
        if (buttonText) buttonText.textContent = 'Account';
        cloudInvitations = [];
        renderSavedInvitations();
        return false;
    }
    let sessionRejected = false;
    try {
        let result;
        if (knownAccount) {
            result = { account: knownAccount };
        } else {
            const response = await apiFetch('/api/account/me', {
                headers: accountHeaders(),
            });
            result = await response.json();
            if (!response.ok) {
                sessionRejected = response.status === 401;
                throw new Error(result.error || 'Account session expired.');
            }
        }
        accountUid = result.account.id || accountUid || accountToken;
        if (accountUid) localStorage.setItem(ACCOUNT_UID_KEY, accountUid);
        if (loggedOut) loggedOut.hidden = true;
        if (loggedIn) loggedIn.hidden = false;
        if (buttonText) buttonText.textContent = 'Cloud account';
        if (emailDisplay) emailDisplay.textContent = result.account.email;
        if (!accountMasterKey) {
            try {
                let rememberedKey = await loadAccountMasterKey(accountUid);
                if (!rememberedKey && accountToken !== accountUid) {
                    rememberedKey = await loadAccountMasterKey(accountToken);
                    if (rememberedKey) await storeAccountMasterKey(accountUid, rememberedKey);
                }
                if (rememberedKey && rememberedKey.type === 'secret'
                    && rememberedKey.algorithm?.name === 'AES-GCM'
                    && rememberedKey.extractable === false
                    && rememberedKey.usages.includes('decrypt')) {
                    accountMasterKey = rememberedKey;
                }
            } catch (error) {
                const status = document.getElementById('accountStatus');
                if (status) status.textContent = error.message || 'Could not restore this device’s cloud key.';
            }
        }
        let syncSucceeded = true;
        if (accountMasterKey) {
            for (const invitation of loadSavedInvitations()) {
                try {
                    await saveCloudInvitation(invitation);
                } catch (error) {
                    const status = document.getElementById('accountStatus');
                    if (status) status.textContent = `Could not sync saved PCs: ${error.message}`;
                    syncSucceeded = false;
                    break;
                }
            }
        }
        const cloudLoaded = await renderCloudInvitations();
        return cloudLoaded && syncSucceeded;
    } catch (error) {
        cloudInvitations = [];
        if (sessionRejected) {
            accountToken = '';
            accountUid = '';
            accountMasterKey = null;
            clearAccountSessionStorage();
            if (loggedOut) loggedOut.hidden = false;
            if (loggedIn) loggedIn.hidden = true;
            if (buttonText) buttonText.textContent = 'Account';
        }
        renderSavedInvitations();
        const status = document.getElementById('accountStatus');
        if (status) status.textContent = error.message || 'Could not refresh the account.';
        return false;
    }
}

async function saveCloudInvitation(invitation) {
    if (!accountToken || !accountMasterKey || !invitation?.token) return false;
    const finishProgress = beginAccountProgress('Saving PC to cloud...');
    try {
        const encrypted = await encryptInvitationToken(invitation.token);
        const response = await apiFetch('/api/account/invitations', {
            method: 'PUT',
            headers: { 'Content-Type': 'application/json', ...accountHeaders() },
            body: JSON.stringify({
                invitation_id: invitation.invitationId,
                host_id: invitation.hostId,
                host_name: invitation.hostName || invitation.hostId,
                expires_at: null,
                ciphertext: encrypted.ciphertext,
                nonce: encrypted.nonce,
            }),
        });
        const result = await response.json();
        if (!response.ok) throw new Error(result.error || 'Could not save this PC to the cloud.');
        cloudInvitations = [{
            invitation_id: invitation.invitationId,
            host_id: invitation.hostId,
            host_name: invitation.hostName || invitation.hostId,
            expires_at: null,
            ciphertext: encrypted.ciphertext,
            nonce: encrypted.nonce,
        }, ...cloudInvitations.filter(item => item.invitation_id !== invitation.invitationId)];
        renderSavedInvitations();
        return true;
    } finally {
        finishProgress();
    }
}

async function removeCloudInvitation(invitationId) {
    if (!accountToken) return true;
    const finishProgress = beginAccountProgress('Removing saved PC...');
    try {
        const response = await apiFetch(`/api/account/invitations/${encodeURIComponent(invitationId)}`, {
            method: 'DELETE',
            headers: accountHeaders(),
        });
        const result = await response.json();
        if (!response.ok) throw new Error(result.error || 'Could not remove this PC from the cloud.');
        return true;
    } catch (error) {
        const status = document.getElementById('accountStatus');
        if (status) status.textContent = error.message || 'Could not remove this PC from the cloud.';
        return false;
    } finally {
        finishProgress();
    }
}

async function renderCloudInvitations() {
    const finishProgress = beginAccountProgress('Loading saved PCs...');
    try {
        if (!accountToken) {
            cloudInvitations = [];
            renderSavedInvitations();
            return true;
        }
        const response = await apiFetch('/api/account/invitations', { headers: accountHeaders() });
        const result = await response.json();
        if (!response.ok) throw new Error(result.error || 'Could not load saved PCs.');
        cloudInvitations = Array.isArray(result.invitations) ? result.invitations : [];
        renderSavedInvitations();
        return true;
    } catch (error) {
        const status = document.getElementById('accountStatus');
        if (status) status.textContent = error.message;
        renderSavedInvitations();
        return false;
    } finally {
        finishProgress();
    }
}

function showAccountModal() {
    document.getElementById('accountModal')?.classList.add('active');
    accountRefresh();
}

function hideAccountModal(event) {
    if (event && event.target !== event.currentTarget) return;
    document.getElementById('accountModal')?.classList.remove('active');
}

function loadSavedInvitations() {
    try {
        const value = JSON.parse(localStorage.getItem(SAVED_INVITATIONS_KEY) || '[]');
        return Array.isArray(value)
            ? value.filter(item => item && typeof item.token === 'string').slice(0, MAX_SAVED_INVITATIONS)
            : [];
    } catch {
        return [];
    }
}

function saveSavedInvitation(invitation) {
    if (!invitation || typeof invitation.token !== 'string') return;
    const saved = loadSavedInvitations().filter(item => item.invitationId !== invitation.invitationId);
    saved.unshift({
        token: invitation.token,
        hostId: invitation.hostId,
        hostName: invitation.hostName || invitation.hostId,
        invitationId: invitation.invitationId,
        oneTime: Boolean(invitation.oneTime),
        savedAtUtc: new Date().toISOString(),
    });
    try {
        localStorage.setItem(SAVED_INVITATIONS_KEY, JSON.stringify(saved.slice(0, MAX_SAVED_INVITATIONS)));
    } catch (error) {
        if (window.RC_VERBOSE) console.warn('Could not save invitation locally', error);
        return;
    }
    renderSavedInvitations();
    if (accountToken && !accountMasterKey) {
        const status = document.getElementById('accountStatus');
        if (status) status.textContent = 'Saved on this device. Sign out and sign in again to enable cloud sync on this device.';
        return Promise.resolve(false);
    }
    if (!accountToken || !accountMasterKey) return Promise.resolve(false);
    return saveCloudInvitation(invitation).then(() => true).catch(error => {
        const status = document.getElementById('accountStatus');
        if (status) status.textContent = `Saved locally, but cloud sync failed: ${error.message}`;
        return false;
    });
}

function removeSavedInvitation(invitationId) {
    const saved = loadSavedInvitations().filter(item => item.invitationId !== invitationId);
    try { localStorage.setItem(SAVED_INVITATIONS_KEY, JSON.stringify(saved)); }
    catch (error) {
        if (window.RC_VERBOSE) console.warn('Could not remove invitation locally', error);
    }
    cloudInvitations = cloudInvitations.filter(item => item.invitation_id !== invitationId);
    renderSavedInvitations();
    removeCloudInvitation(invitationId).catch(() => {});
}

function renderSavedInvitations() {
    const container = document.getElementById('savedInvitations');
    if (!container) return;
    const cloudKeyNotice = document.getElementById('accountCloudKeyNotice');
    if (cloudKeyNotice) cloudKeyNotice.hidden = !accountToken || Boolean(accountMasterKey) || cloudInvitations.length === 0;
    container.replaceChildren();
    const saved = loadSavedInvitations();
    const merged = new Map(saved.map(item => [item.invitationId, { local: item, cloud: null }]));
    for (const item of cloudInvitations) {
        const existing = merged.get(item.invitation_id);
        if (existing) existing.cloud = item;
        else merged.set(item.invitation_id, { local: null, cloud: item });
    }
    if (!merged.size) {
        container.hidden = true;
        return;
    }
    container.hidden = false;
    for (const { local, cloud } of merged.values()) {
        const invitationId = cloud?.invitation_id || local.invitationId;
        const hostName = cloud?.host_name || local?.hostName || local?.hostId || cloud?.host_id;
        const row = document.createElement('div');
        row.className = 'saved-invitation';
        const main = document.createElement('button');
        main.type = 'button';
        main.className = 'saved-invitation-main btn btn-ghost';
        const name = document.createElement('span');
        name.className = 'saved-invitation-name';
        name.textContent = hostName;
        const detail = document.createElement('span');
        detail.className = 'saved-invitation-detail';
        if (cloud) {
            detail.textContent = local
                ? 'Saved in cloud · available on this device'
                : accountMasterKey
                    ? 'Saved in cloud'
                    : 'Saved in cloud · sign in again on this device to connect';
        } else {
            detail.textContent = `Saved locally · ${local.oneTime ? 'one-time access' : 'reusable access'}`;
        }
        main.append(name, detail);
        main.disabled = !local && !accountMasterKey;
        main.addEventListener('click', async () => {
            try {
                const token = local?.token || await decryptInvitationToken(cloud.ciphertext, cloud.nonce);
                const input = document.getElementById('invitationInput');
                if (input) input.value = token;
                const form = document.getElementById('invitationForm');
                if (form) form.requestSubmit();
            } catch (error) {
                const status = document.getElementById('accountStatus');
                if (status) status.textContent = error.message;
            }
        });
        const remove = document.createElement('button');
        remove.type = 'button';
        remove.className = 'recent-delete';
        remove.title = cloud ? 'Remove saved PC' : 'Remove saved invitation';
        remove.setAttribute('aria-label', `Remove saved PC ${hostName}`);
        remove.innerHTML = '<i class="fa fa-trash" aria-hidden="true"></i>';
        remove.addEventListener('click', () => {
            if (local) {
                removeSavedInvitation(invitationId);
                return;
            }
            removeCloudInvitation(invitationId).then(removed => {
                if (removed) renderCloudInvitations();
            });
        });
        row.append(main, remove);
        container.append(row);
    }
}

async function createSdpAuthenticationTag(type, sessionId, sdp, opaqueSessionKey = activeSessionKey) {
    if (typeof opaqueSessionKey !== 'string') throw new Error('The invitation session key is unavailable.');
    const message = new TextEncoder().encode(`remote-control/sdp/v1|${type}|${sessionId}|${sdp}`);
    const keyBytes = decodeBase64Url(opaqueSessionKey);
    let signature;
    if (crypto.subtle?.importKey) {
        const key = await crypto.subtle.importKey(
            'raw', keyBytes, { name: 'HMAC', hash: 'SHA-256' }, false, ['sign']);
        signature = new Uint8Array(await crypto.subtle.sign('HMAC', key, message));
    } else {
        signature = hmacSha256(keyBytes, message);
    }
    return btoa(String.fromCharCode(...signature)).replace(/\+/g, '-').replace(/\//g, '_').replace(/=+$/g, '');
}

function sha256(bytes) {
    const constants = new Uint32Array([
        0x428a2f98, 0x71374491, 0xb5c0fbcf, 0xe9b5dba5, 0x3956c25b, 0x59f111f1, 0x923f82a4, 0xab1c5ed5,
        0xd807aa98, 0x12835b01, 0x243185be, 0x550c7dc3, 0x72be5d74, 0x80deb1fe, 0x9bdc06a7, 0xc19bf174,
        0xe49b69c1, 0xefbe4786, 0x0fc19dc6, 0x240ca1cc, 0x2de92c6f, 0x4a7484aa, 0x5cb0a9dc, 0x76f988da,
        0x983e5152, 0xa831c66d, 0xb00327c8, 0xbf597fc7, 0xc6e00bf3, 0xd5a79147, 0x06ca6351, 0x14292967,
        0x27b70a85, 0x2e1b2138, 0x4d2c6dfc, 0x53380d13, 0x650a7354, 0x766a0abb, 0x81c2c92e, 0x92722c85,
        0xa2bfe8a1, 0xa81a664b, 0xc24b8b70, 0xc76c51a3, 0xd192e819, 0xd6990624, 0xf40e3585, 0x106aa070,
        0x19a4c116, 0x1e376c08, 0x2748774c, 0x34b0bcb5, 0x391c0cb3, 0x4ed8aa4a, 0x5b9cca4f, 0x682e6ff3,
        0x748f82ee, 0x78a5636f, 0x84c87814, 0x8cc70208, 0x90befffa, 0xa4506ceb, 0xbef9a3f7, 0xc67178f2,
    ]);
    const state = new Uint32Array([
        0x6a09e667, 0xbb67ae85, 0x3c6ef372, 0xa54ff53a,
        0x510e527f, 0x9b05688c, 0x1f83d9ab, 0x5be0cd19,
    ]);
    const rotate = (value, count) => (value >>> count) | (value << (32 - count));
    const paddedLength = Math.ceil((bytes.length + 9) / 64) * 64;
    const padded = new Uint8Array(paddedLength);
    padded.set(bytes);
    padded[bytes.length] = 0x80;
    const view = new DataView(padded.buffer);
    const bits = bytes.length * 8;
    view.setUint32(paddedLength - 8, Math.floor(bits / 0x100000000));
    view.setUint32(paddedLength - 4, bits >>> 0);
    const words = new Uint32Array(64);
    for (let offset = 0; offset < paddedLength; offset += 64) {
        for (let index = 0; index < 16; index++) words[index] = view.getUint32(offset + index * 4);
        for (let index = 16; index < 64; index++) {
            const x = words[index - 15];
            const y = words[index - 2];
            const s0 = rotate(x, 7) ^ rotate(x, 18) ^ (x >>> 3);
            const s1 = rotate(y, 17) ^ rotate(y, 19) ^ (y >>> 10);
            words[index] = (words[index - 16] + s0 + words[index - 7] + s1) >>> 0;
        }
        let a = state[0], b = state[1], c = state[2], d = state[3];
        let e = state[4], f = state[5], g = state[6], h = state[7];
        for (let index = 0; index < 64; index++) {
            const sum1 = rotate(e, 6) ^ rotate(e, 11) ^ rotate(e, 25);
            const choose = (e & f) ^ (~e & g);
            const temp1 = (h + sum1 + choose + constants[index] + words[index]) >>> 0;
            const sum0 = rotate(a, 2) ^ rotate(a, 13) ^ rotate(a, 22);
            const majority = (a & b) ^ (a & c) ^ (b & c);
            const temp2 = (sum0 + majority) >>> 0;
            h = g; g = f; f = e; e = (d + temp1) >>> 0;
            d = c; c = b; b = a; a = (temp1 + temp2) >>> 0;
        }
        state[0] = (state[0] + a) >>> 0; state[1] = (state[1] + b) >>> 0;
        state[2] = (state[2] + c) >>> 0; state[3] = (state[3] + d) >>> 0;
        state[4] = (state[4] + e) >>> 0; state[5] = (state[5] + f) >>> 0;
        state[6] = (state[6] + g) >>> 0; state[7] = (state[7] + h) >>> 0;
    }
    const output = new Uint8Array(32);
    const outputView = new DataView(output.buffer);
    state.forEach((value, index) => outputView.setUint32(index * 4, value));
    return output;
}

function hmacSha256(key, message) {
    const blockSize = 64;
    let keyBytes = key;
    if (keyBytes.length > blockSize) keyBytes = sha256(keyBytes);
    const inner = new Uint8Array(blockSize + message.length);
    const outer = new Uint8Array(blockSize + 32);
    for (let index = 0; index < blockSize; index++) {
        const value = keyBytes[index] || 0;
        inner[index] = value ^ 0x36;
        outer[index] = value ^ 0x5c;
    }
    inner.set(message, blockSize);
    outer.set(sha256(inner), blockSize);
    return sha256(outer);
}

async function verifySdpAuthenticationTag(type, sessionId, sdp, tag, opaqueSessionKey = activeSessionKey) {
    if (typeof tag !== 'string' || !/^[A-Za-z0-9_-]{43}$/.test(tag)) return false;
    const expected = await createSdpAuthenticationTag(type, sessionId, sdp, opaqueSessionKey);
    const left = decodeBase64Url(expected);
    const right = decodeBase64Url(tag);
    if (left.length !== right.length) return false;
    let difference = 0;
    for (let index = 0; index < left.length; index++) difference |= left[index] ^ right[index];
    return difference === 0;
}

socket.on('connect_error', (err) => {
    console.error('Socket connect error', err);
});

let isConnected = false;
let selectedHost = null;
let viewSwitchTimer = null;
let keyboardTabSwitchTimer = null;
let activeSessionId = null;
let activeSessionKey = null;
let retryInvitation = null;
let retryPassword = '';
let invitationSubmitting = false;
const SAVED_INVITATIONS_KEY = 'remoteControl.savedInvitations.v1';
const MAX_SAVED_INVITATIONS = 12;
const ACCOUNT_TOKEN_KEY = 'remoteControl.accountToken.v1';
const ACCOUNT_UID_KEY = 'remoteControl.accountUid.v1';
let accountToken = '';
let accountUid = '';
let accountMasterKey = null;
let accountActionInProgress = false;
let accountBackgroundRefresh = Promise.resolve(false);
let accountRefreshPromise = null;
let accountProgressOperations = [];
let accountProgressOperationId = 0;
let cloudInvitations = [];
let rtcSetupGeneration = 0;
let pointerChannel = null;
let statsTimer = null;
let statsPrevious = null;
let latestHostInfo = null;
const pendingPings = new Map();
const pressedKeys = new Set();
const pressedButtons = new Set();
let pointerSender = RemoteCore.createPointerSender(() => pointerChannel, () => performance.now(), requestAnimationFrame, cancelAnimationFrame);
let webrtcPeer = null;
let webrtcChannel = null;
let webrtcReady = false;
let remoteMediaStream = null;
let pendingRemoteCandidates = [];
let remoteDescriptionSet = false;
let nativeCursor = null;
let cursorImageGeneration = 0;

let lastMouseX = 0, lastMouseY = 0;
let mouseSetupDone = false;
const TAP_MAX_MS = 250;
const TOUCHPAD_SENSITIVITY = 1.6;

let noticeTimer = null;
let noticeHideTimer = null;

function showNotice(message, type = 'info') {
    const notice = document.getElementById('appNotice');
    if (!notice) return;
    clearTimeout(noticeTimer);
    clearTimeout(noticeHideTimer);
    if (!message) {
        notice.className = 'app-notice';
        noticeHideTimer = setTimeout(() => {
            notice.textContent = '';
        }, 180);
        return;
    }
    notice.className = `app-notice ${type}`;
    notice.textContent = message;
    if (type !== 'loading') {
        noticeTimer = setTimeout(() => {
            notice.className = 'app-notice';
            noticeHideTimer = setTimeout(() => {
                notice.textContent = '';
            }, 180);
        }, 3200);
    }
}

function getStatusElement() {
    const state = { _className: '', _textContent: '' };
    Object.defineProperties(state, {
        className: {
            set(value) { state._className = value || ''; },
            get() { return state._className; }
        },
        textContent: {
            set(value) {
                state._textContent = value || '';
                const type = state._className.includes('error') ? 'error'
                    : state._className.includes('loading') ? 'loading' : 'info';
                if (type !== 'info') {
                    showNotice(state._textContent, type);
                }
            },
            get() { return state._textContent; }
        }
    });
    return state;
}

let isMobileBrowser = detectMobileBrowser();
let isMobileTouchSession = () => isMobileBrowser;
let suppressConnectionOverlay = false;
let retryInProgress = false;
let webrtcConnectionTimer = null;
let connectAttemptTimer = null;
let connectAttemptId = 0;
let hostDataSendingEnabled = true;
let clientDataSendingEnabled = true;
let touchInputMode = 'touchpad';
let directTouch = null;
let usingPhysicalMouse = false;
let touchGesture = null;
let touchpadHold = null;
let screenZoom = 1;
let screenOffsetX = 0;
let screenOffsetY = 0;
let pinchGesture = null;
let ignoreMouseUntil = 0;
const STREAM_SETTINGS_STORAGE_KEY = 'remoteControl.streamSettings';
const QUALITY_PROFILES = ['low', 'medium', 'high'];
const CLIENT_CONNECT_TIMEOUT = 90000;
const WEBRTC_CONNECTION_TIMEOUT = 20000;

const headerDragState = {
    active: false,
    startX: 0,
    startScrollLeft: 0,
    trackWidth: 0,
    maxScroll: 0
};

function detectMobileBrowser() {
    const userAgentData = navigator.userAgentData;
    const userAgent = navigator.userAgent || '';
    const mobileUserAgent = /android|iphone|ipod|mobile/i.test(userAgent.toLowerCase());
    const mobileUserAgentData = userAgentData && userAgentData.mobile === true;
    return mobileUserAgentData || mobileUserAgent || navigator.maxTouchPoints > 1;
}

function updateHeaderScrollbar() {
    const headerEl = document.getElementById('headerEl');
    const headerScrollbar = document.querySelector('.header-scrollbar');
    const thumb = document.querySelector('.header-scrollbar-thumb');
    const track = document.querySelector('.header-scrollbar-track');
    if (!headerScrollbar || !headerEl || !thumb || !track) {
        return;
    }

    const maxScroll = headerEl.scrollWidth - headerEl.clientWidth;
    const trackWidth = track.getBoundingClientRect().width || 1;
    if (maxScroll <= 1) {
        thumb.style.width = '0px';
        thumb.style.left = '0px';
        headerScrollbar.style.display = 'none';
        return;
    }

    const ratio = Math.max(0.18, headerEl.clientWidth / headerEl.scrollWidth);
    const thumbWidth = Math.max(24, ratio * trackWidth);
    const progress = headerEl.scrollLeft / maxScroll;
    const left = progress * Math.max(0, trackWidth - thumbWidth);

    headerScrollbar.style.display = 'block';
    thumb.style.width = thumbWidth + 'px';
    thumb.style.left = left + 'px';
    headerDragState.trackWidth = trackWidth;
    headerDragState.maxScroll = maxScroll;
}

function startHeaderDrag(event) {
    const headerEl = document.getElementById('headerEl');
    const thumb = document.querySelector('.header-scrollbar-thumb');
    const track = document.querySelector('.header-scrollbar-track');
    if (!headerEl || !thumb || !track) {
        return;
    }

    if (event.pointerType === 'mouse' && event.button !== 0) {
        return;
    }

    event.preventDefault();
    event.stopPropagation();
    headerDragState.active = true;
    headerDragState.startX = event.clientX;
    headerDragState.startScrollLeft = headerEl.scrollLeft;
    headerDragState.trackWidth = track.getBoundingClientRect().width || 1;
    headerDragState.maxScroll = headerEl.scrollWidth - headerEl.clientWidth;
    thumb.setPointerCapture?.(event.pointerId);
}

function moveHeaderDrag(event) {
    const headerEl = document.getElementById('headerEl');
    const thumb = document.querySelector('.header-scrollbar-thumb');
    if (!headerEl || !thumb || !headerDragState.active || headerDragState.maxScroll <= 1) {
        return;
    }

    const delta = event.clientX - headerDragState.startX;
    const thumbWidth = thumb.getBoundingClientRect().width || 24;
    const trackWidth = headerDragState.trackWidth || 1;
    const usableTrack = Math.max(1, trackWidth - thumbWidth);
    const scrollDelta = (delta / usableTrack) * headerDragState.maxScroll;
    headerEl.scrollLeft = Math.max(0, Math.min(headerDragState.maxScroll, headerDragState.startScrollLeft + scrollDelta));
    updateHeaderScrollbar();
}

function endHeaderDrag() {
    headerDragState.active = false;
}

function applyInvitationFromLocation() {
    const invitationToken = new URLSearchParams(location.hash.slice(1)).get('invite');
    if (!invitationToken) return false;
    const input = document.getElementById('invitationInput');
    const info = document.getElementById('invitationInfo');
    if (!input || !info) return false;

    history.replaceState(null, '', `${location.pathname}${location.search}`);
    input.value = invitationToken;
    try {
        const invitation = parseInvitation(invitationToken);
        const hostName = invitation.hostName || invitation.hostId;
        const expiry = invitation.expiresAtUtc
            ? new Date(invitation.expiresAtUtc).toLocaleString()
            : null;
        info.textContent = `Invitation for ${hostName}. ${expiry
            ? `First use by ${expiry}.`
            : invitation.oneTime
                ? 'One-time invitation; reconnect availability is controlled by the host.'
                : 'Valid until the owner revokes it.'} Select Connect to continue.`;
    } catch (error) {
        info.textContent = error.message;
    }
    input.focus({ preventScroll: true });
    return true;
}

window.addEventListener('load', () => {
    applyInvitationFromLocation();
    setTouchInputMode(getStoredTouchInputMode());
    setupMouseEvents();
    const bottomPanel = document.getElementById('bottomPanel');
    if (bottomPanel) {
        bottomPanel.classList.remove('is-open');
        bottomPanel.setAttribute('aria-hidden', 'true');
    }
    const releaseModifiers = document.getElementById('releaseVirtualModifiersButton');
    if (releaseModifiers) releaseModifiers.hidden = true;
    const rightPanel = document.getElementById('rightPanel');
    if (rightPanel && !rightPanel.classList.contains('collapsed')) {
        rightPanel.classList.add('collapsed');
    }
    const headerEl = document.getElementById('headerEl');
    const thumb = document.querySelector('.header-scrollbar-thumb');
    const track = document.querySelector('.header-scrollbar-track');
    let _headerResizeTimeout = null;
    const _scheduleHeaderUpdate = () => {
        if (_headerResizeTimeout) clearTimeout(_headerResizeTimeout);
        _headerResizeTimeout = setTimeout(updateHeaderScrollbar, 30);
    };
    if (headerEl) {
        headerEl.addEventListener('scroll', updateHeaderScrollbar);
        try {
            const ro = new ResizeObserver(_scheduleHeaderUpdate);
            ro.observe(headerEl);
        } catch (e) {
        }
        try {
            const mo = new MutationObserver(_scheduleHeaderUpdate);
            mo.observe(headerEl, { childList: true, subtree: true, attributes: true });
        } catch (e) {
        }
    }
    if (thumb) {
        thumb.addEventListener('pointerdown', startHeaderDrag);
        thumb.addEventListener('pointermove', moveHeaderDrag);
        thumb.addEventListener('pointerup', endHeaderDrag);
        thumb.addEventListener('pointercancel', endHeaderDrag);
        thumb.addEventListener('lostpointercapture', endHeaderDrag);
    }
    if (track) {
        track.addEventListener('pointerdown', (event) => {
            const headerEl = document.getElementById('headerEl');
            const thumb = document.querySelector('.header-scrollbar-thumb');
            if (!headerEl || !thumb) {
                return;
            }

            if (event.pointerType === 'mouse' && event.button !== 0) {
                return;
            }

            event.preventDefault();
            const thumbRect = thumb.getBoundingClientRect();
            const clickX = event.clientX;
            const maxScroll = headerEl.scrollWidth - headerEl.clientWidth;
            if (maxScroll <= 1) {
                return;
            }
            const ratio = Math.max(0, Math.min(1, (clickX - track.getBoundingClientRect().left) / track.getBoundingClientRect().width));
            headerEl.scrollLeft = ratio * maxScroll;
            updateHeaderScrollbar();
        });
    }
    window.addEventListener('pointermove', moveHeaderDrag);
    window.addEventListener('pointerup', endHeaderDrag);
    window.addEventListener('resize', () => {
        updateHeaderWidth();
    });
    renderSavedInvitations();
    accountRefresh();
    updateHeaderWidth();
});

window.addEventListener('hashchange', applyInvitationFromLocation);

function showSetupModal() {
    document.getElementById('setupModal').classList.add('active');
}

function hideSetupModal(event) {
    if (event && event.target !== event.currentTarget) return;
    document.getElementById('setupModal').classList.remove('active');
}

function clearConnectAttemptTimer() {
    if (connectAttemptTimer) {
        clearTimeout(connectAttemptTimer);
        connectAttemptTimer = null;
    }
}

function clearWebRTCConnectionTimer() {
    if (webrtcConnectionTimer) {
        clearTimeout(webrtcConnectionTimer);
        webrtcConnectionTimer = null;
    }
}

function startWebRTCConnectionTimer(peer) {
    clearWebRTCConnectionTimer();
    webrtcConnectionTimer = setTimeout(async () => {
        if (peer !== webrtcPeer || webrtcReady) return;
        webrtcConnectionTimer = null;
        await failWebRTCConnection('WebRTC connection timed out.', 'The WebRTC connection could not be established. Retry to try again.');
    }, WEBRTC_CONNECTION_TIMEOUT);
}

function startConnectAttemptTimer(address, attemptId) {
    clearConnectAttemptTimer();
    connectAttemptTimer = setTimeout(() => {
        if (attemptId !== connectAttemptId || selectedHost !== address) return;
        connectAttemptTimer = null;
        connectAttemptId++;
        const invitationButton = document.getElementById('invitationConnectButton');
        if (invitationButton) invitationButton.disabled = false;
        const statusDiv = getStatusElement();
        statusDiv.className = 'status error';
        statusDiv.textContent = 'Connection timed out. The host did not respond.';
        apiFetch('/api/disconnect', {
            method: 'POST',
            headers: { 'Content-Type': 'application/json' },
            body: JSON.stringify({ socket_id: socket.id })
        }).catch(() => { });
    }, CLIENT_CONNECT_TIMEOUT);
}

async function submitInvitation(event) {
    event.preventDefault();
    const input = document.getElementById('invitationInput');
    const passwordInput = document.getElementById('hostPassword');
    const info = document.getElementById('invitationInfo');
    try {
        const enteredValue = input.value.trim();
        if (/^[0-9]{12}$/.test(enteredValue) && info) info.textContent = 'Finding this PC on the relay...';
        const invitation = await resolveInvitationInput(enteredValue);
        const password = passwordInput?.value || '';
        if (password.length < 12 || password.length > 128 || /[\u0000-\u001f\u007f]/.test(password)) {
            throw new Error('Enter the host password (12–128 characters).');
        }
        if (info) info.textContent = `Connecting to ${invitation.hostName || invitation.hostId}...`;
        await connectUsingInvitation(invitation, password);
    } catch (error) {
        if (info) info.textContent = error.message || 'Could not use this invitation.';
        showNotice(error.message || 'Could not use this invitation.', 'error');
    }
}

async function waitForSocketConnection() {
    if (socket.connected) return;
    await new Promise((resolve, reject) => {
        const timer = setTimeout(() => {
            socket.off('connect', connected);
            reject(new Error('Could not connect to the relay. Please try again.'));
        }, 10000);
        const connected = () => {
            clearTimeout(timer);
            resolve();
        };
        socket.once('connect', connected);
    });
}

async function disconnectPendingInvitation(sessionId) {
    try {
        await apiFetch('/api/disconnect', {
            method: 'POST',
            headers: { 'Content-Type': 'application/json' },
            body: JSON.stringify({ socket_id: socket.id, session_id: sessionId }),
        });
    } catch (error) {
        if (window.RC_VERBOSE) console.warn('Could not cancel pending invitation login', error);
    }
}

function createOpaqueCredential(invitationCode, password) {
    return `${invitationCode}:${password}`;
}

async function connectUsingInvitation(invitation, password) {
    if (!invitation || (typeof invitation.token !== 'string' && !/^[0-9]{12}$/.test(invitation.relayCode || ''))) {
        throw new Error('Invalid invitation or PC ID.');
    }
    if (typeof password !== 'string' || password.length < 12 || password.length > 128
        || /[\u0000-\u001f\u007f]/.test(password)) {
        throw new Error('Enter the host password (12–128 characters).');
    }
    if (!socket.connected) await waitForSocketConnection();
    if (invitationSubmitting) return;
    invitationSubmitting = true;
    activeSessionKey = null;
    retryInvitation = invitation;
    retryPassword = password;
    selectedHost = invitation.hostId;
    hideConnectionOverlay();
    const attemptId = ++connectAttemptId;
    startConnectAttemptTimer(selectedHost, attemptId);
    const button = document.getElementById('invitationConnectButton');
    if (button) button.disabled = true;
    const statusDiv = getStatusElement();
    statusDiv.className = 'status loading';
    statusDiv.textContent = 'Verifying invitation...';
    let pendingSessionId = null;
    try {
        const { client, ready } = await opaqueClientModule;
        await ready;
        const opaqueCredential = createOpaqueCredential(invitation.code, password);
        const login = client.startLogin({ password: opaqueCredential });
        const challengeResponse = await apiFetch('/api/opaque/start', {
            method: 'POST',
            headers: { 'Content-Type': 'application/json' },
            body: JSON.stringify({
                host_id: invitation.hostId,
                invitation_id: invitation.invitationId,
                start_login_request: login.startLoginRequest,
                socket_id: socket.id,
            }),
        });
        const challenge = await challengeResponse.json();
        if (!challengeResponse.ok || challenge.status !== 'challenge_ready') {
            throw new Error(challenge.error || 'The invitation could not be verified.');
        }
        pendingSessionId = challenge.session_id;
        if (attemptId !== connectAttemptId) {
            await disconnectPendingInvitation(pendingSessionId);
            pendingSessionId = null;
            return;
        }
        const finish = client.finishLogin({
            clientLoginState: login.clientLoginState,
            loginResponse: challenge.login_response,
            password: opaqueCredential,
            keyStretching: OPAQUE_KEY_STRETCHING,
        });
        if (!finish || finish.serverStaticPublicKey !== invitation.serverPublicKey) {
            await disconnectPendingInvitation(pendingSessionId);
            pendingSessionId = null;
            throw new Error('Invitation verification failed. Check the link or ask the owner for a new one.');
        }
        activeSessionKey = finish.sessionKey;
        statusDiv.textContent = 'Waiting for the host owner...';
        const finishResponse = await apiFetch('/api/opaque/finish', {
            method: 'POST',
            headers: { 'Content-Type': 'application/json' },
            body: JSON.stringify({
                finish_login_request: finish.finishLoginRequest,
                session_id: challenge.session_id,
                socket_id: socket.id,
            }),
        });
        const result = await finishResponse.json();
        if (attemptId !== connectAttemptId) {
            if (pendingSessionId) await disconnectPendingInvitation(pendingSessionId);
            pendingSessionId = null;
            return;
        }
        if (!finishResponse.ok || result.status !== 'connected') {
            activeSessionKey = null;
            throw new Error(result.error || 'The password was rejected or the host owner did not approve the connection.');
        }
        saveSavedInvitation(invitation);
        const passwordInput = document.getElementById('hostPassword');
        if (passwordInput) passwordInput.value = '';
    } catch (error) {
        if (pendingSessionId) await disconnectPendingInvitation(pendingSessionId);
        if (attemptId === connectAttemptId) {
            clearConnectAttemptTimer();
            if (button) button.disabled = false;
            statusDiv.className = 'status error';
            statusDiv.textContent = error.message || 'Could not connect using this invitation.';
            const info = document.getElementById('invitationInfo');
            if (info) info.textContent = error.message || 'Could not connect using this invitation.';
            retryPassword = '';
            activeSessionKey = null;
        }
    } finally {
        if (attemptId === connectAttemptId) invitationSubmitting = false;
    }
}

function showConnectionOverlay(title, message) {
    const overlay = document.getElementById('connectionOverlay');
    const titleEl = document.getElementById('connectionOverlayTitle');
    const textEl = document.getElementById('connectionOverlayText');
    if (!overlay || !titleEl || !textEl) return;
    titleEl.textContent = title || 'Connection lost';
    textEl.textContent = message || 'The remote session was interrupted. Retry to reconnect.';
    overlay.style.display = 'flex';
}

function hideConnectionOverlay() {
    const overlay = document.getElementById('connectionOverlay');
    if (overlay) {
        overlay.style.display = 'none';
    }
}

async function failWebRTCConnection(statusMessage, overlayMessage) {
    if (retryInProgress || suppressConnectionOverlay) return;
    const endedSessionId = activeSessionId;
    suppressConnectionOverlay = true;
    await closeWebRTCConnection();
    suppressConnectionOverlay = false;
    const statusDiv = getStatusElement();
    statusDiv.className = 'status error';
    statusDiv.textContent = statusMessage;
    showConnectionOverlay('Connection failed', overlayMessage);
    
    const invitationButton = document.getElementById('invitationConnectButton');
    if (invitationButton) invitationButton.disabled = false;
    const invitationInfo = document.getElementById('invitationInfo');
    if (invitationInfo) invitationInfo.textContent = '';

    apiFetch('/api/disconnect', {
        method: 'POST',
        headers: { 'Content-Type': 'application/json' },
        body: JSON.stringify({ socket_id: socket.id, session_id: endedSessionId })
    }).catch(() => { });
}

async function retryConnection() {
    if (retryInProgress) {
        return;
    }

    retryInProgress = true;
    hideConnectionOverlay();
    if (!retryInvitation) {
        retryInProgress = false;
        disconnectAndBack();
        return;
    }

    suppressConnectionOverlay = true;
    selectedHost = retryInvitation.hostId;
    const endedSessionId = activeSessionId;
    await closeWebRTCConnection();
    hideConnectionOverlay();

    const statusDiv = getStatusElement();
    if (statusDiv) {
        statusDiv.className = 'status loading';
        statusDiv.textContent = 'Reconnecting...';
    }

    try {
        if (endedSessionId) await apiFetch('/api/disconnect', {
            method: 'POST', headers: { 'Content-Type': 'application/json' },
            body: JSON.stringify({ socket_id: socket.id, session_id: endedSessionId })
        });
        suppressConnectionOverlay = false;
        await connectUsingInvitation(retryInvitation, retryPassword);
    } catch (err) {
        console.error('[browser] retry request failed', err);
        suppressConnectionOverlay = false;
        if (statusDiv) {
            statusDiv.className = 'status error';
            statusDiv.textContent = 'Retry failed';
        }
        showConnectionOverlay('Retry failed', 'The relay could not be reached. Please try again.');
    } finally {
        retryInProgress = false;
    }
}

async function closeWebRTCConnection() {
    releaseAllInputs();
    closeTouchModePanel();
    rtcSetupGeneration++;
    activeSessionId = null;
    activeSessionKey = null;
    clearWebRTCConnectionTimer();
    clearInterval(statsTimer);
    statsTimer = null;
    statsPrevious = null;
    latestHostInfo = null;
    pendingPings.clear();
    renderConnectionStats();
    document.getElementById('hostStreamInfo').textContent = 'Waiting for host details';
    isConnected = false;
    screenZoom = 1;
    screenOffsetX = 0;
    screenOffsetY = 0;
    const screenContent = document.getElementById('screenContent');
    if (screenContent) {
        screenContent.style.transform = 'scale(1)';
        screenContent.style.transformOrigin = '0 0';
    }
    const channel = webrtcChannel;
    const pointer = pointerChannel;
    const peer = webrtcPeer;
    webrtcChannel = null;
    pointerChannel = null;
    webrtcPeer = null;
    webrtcReady = false;
    remoteDescriptionSet = false;
    pendingRemoteCandidates = [];
    if (channel) { try { channel.close(); } catch (_) {} }
    if (pointer) { try { pointer.close(); } catch (_) {} }
    if (peer) { try { peer.close(); } catch (_) {} }
    const remoteVideo = document.getElementById('remoteVideo');
    if (remoteVideo) {
        remoteVideo.classList.remove('control-cursor');
        remoteVideo.pause();
        remoteVideo.srcObject = null;
    }
    const remoteAudio = document.getElementById('remoteAudio');
    remoteAudio.pause();
    remoteAudio.srcObject = null;
    remoteAudio.muted = true;
    updateTransmissionToggle('audioToggle', 'System audio', false);
    remoteMediaStream = null;
    nativeCursor = null;
    cursorImageGeneration++;
    const cursor = document.getElementById('remoteCursorCircle');
    cursor.classList.remove('native-cursor');
    cursor.style.backgroundImage = '';
    cursor.style.display = 'none';
    const keyboardInput = document.getElementById('keyboardInput');
    if (keyboardInput) keyboardInput.value = '';
    resetControlPanels();
}

function resetControlPanels() {
    clearTimeout(keyboardTabSwitchTimer);
    hostDataSendingEnabled = true;
    clientDataSendingEnabled = true;
    updateTransmissionToggle('hostDataToggle', 'Host data', true);
    updateTransmissionToggle('clientDataToggle', 'Client commands', true);
    const bottomPanel = document.getElementById('bottomPanel');
    if (bottomPanel) {
        bottomPanel.classList.remove('is-open');
        bottomPanel.setAttribute('aria-hidden', 'true');
    }
    const tab = document.querySelector('.panel-toolbar button.active');
    if (tab) tab.classList.remove('active');
    const buttons = document.querySelectorAll('.panel-toolbar button');
    buttons.forEach(btn => btn.classList.remove('active'));
    const tabs = document.querySelectorAll('.panel-tab');
    tabs.forEach(el => el.classList.remove('active'));
    const defaultButton = document.querySelector('.panel-toolbar button[data-tab="textinput"]');
    const defaultTab = document.getElementById('panel-textinput');
    if (defaultButton) defaultButton.classList.add('active');
    if (defaultTab) defaultTab.classList.add('active');
    setTouchInputMode(getStoredTouchInputMode());
}

function getStoredTouchInputMode() {
    try {
        return localStorage.getItem('remoteControl.touchInputMode') === 'touch' ? 'touch' : 'touchpad';
    } catch (error) {
        return 'touchpad';
    }
}

function finishDirectTouch(canceled, touch) {
    if (!directTouch) return;
    const contact = directTouch;
    directTouch = null;
    ignoreMouseUntil = Date.now() + 500;
    if (!canceled && touch && touch.identifier === contact.pointerId) {
        const end = RemoteCore.touchContact(getVideoContentRect(), touch, screenWidth, screenHeight);
        if (end) Object.assign(contact, end);
    }
    sendCommand({ type: canceled ? 'touch_cancel' : 'touch_up', ...contact }, { allowWhenDisabled: true });
}

function releaseTouchpadHold(sendClick) {
    if (!touchpadHold) return;
    if (touchpadHold.timer) clearTimeout(touchpadHold.timer);
    touchpadHold = null;
    const position = { button: 'left', x: lastMouseX / screenWidth, y: lastMouseY / screenHeight, normalized: true };
    sendCommand({ type: 'mouse_up', ...position });
    if (sendClick) sendCommand({ type: 'mouse_click', ...position });
}

function setTouchInputMode(mode) {
    const next = mode === 'touchpad' ? 'touchpad' : 'touch';
    if (next !== touchInputMode) {
        finishDirectTouch(true);
        releaseTouchpadHold(false);
        touchGesture = null;
        pinchGesture = null;
        usingPhysicalMouse = false;
        touchInputMode = next;
        updateCursorDisplay();
    }
    try {
        localStorage.setItem('remoteControl.touchInputMode', touchInputMode);
    } catch (error) {
    }
    document.querySelectorAll('.mode-option').forEach(button => {
        const active = button.dataset.mode === touchInputMode;
        button.classList.toggle('active', active);
        button.setAttribute('aria-pressed', String(active));
    });
    const description = document.getElementById('touchModeDescription');
    if (description) {
        description.textContent = touchInputMode === 'touchpad'
            ? 'Touchpad selected. Swipe anywhere to move the remote cursor.'
            : 'Direct touch selected. Use one finger for Windows touch. A second finger cancels the touch and starts zoom or scroll.';
    }
}

function getStoredStreamSettings() {
    try {
        const stored = JSON.parse(localStorage.getItem(STREAM_SETTINGS_STORAGE_KEY) || '{}');
        const quality = QUALITY_PROFILES.includes(stored.quality) ? stored.quality : 'high';
        const fps = [15, 30, 60].includes(Number(stored.fps)) ? Number(stored.fps) : 60;
        const bitrateKbps = [1000, 2500, 5000, 10000, 20000].includes(Number(stored.bitrateKbps)) ? Number(stored.bitrateKbps) : 0;
        return { quality, fps, bitrateKbps };
    } catch (error) {
        return { quality: 'high', fps: 60 };
    }
}

function saveStreamSettings(settings) {
    try {
        localStorage.setItem(STREAM_SETTINGS_STORAGE_KEY, JSON.stringify(settings));
    } catch (error) {
    }
}

function applyStoredStreamSettings() {
    const settings = getStoredStreamSettings();
    const fpsSelect = document.getElementById('fpsSelect');
    if (fpsSelect && [15, 30, 60].includes(settings.fps)) fpsSelect.value = String(settings.fps);
    document.getElementById('bitrateSelect').value = String(settings.bitrateKbps || 0);
    document.querySelectorAll('[data-quality]').forEach(button => {
        button.classList.toggle('active', button.dataset.quality === settings.quality);
    });
    return settings;
}

function renderConnectionStats(metrics = {}) {
    const show = (id, value, suffix, digits = 0) => {
        document.getElementById(id).textContent = Number.isFinite(value) ? `${value.toFixed(digits)} ${suffix}` : '\u2014';
    };
    show('statFps', metrics.fps, 'FPS', 1);
    show('statMbps', metrics.mbps, 'Mbps', 2);
    show('statRtt', metrics.rttMs, 'ms');
    show('statLoss', Number.isFinite(metrics.loss) ? metrics.loss * 100 : null, '%', 1);
    show('statJitter', metrics.jitterMs, 'ms', 1);
    show('statJitterDelay', metrics.jitterDelayMs, 'ms', 1);
    document.getElementById('statRoute').textContent = metrics.route || 'Waiting';
}

function startConnectionStats(pc) {
    clearInterval(statsTimer);
    statsPrevious = null;
    let collecting = false;
    statsTimer = setInterval(async () => {
        if (pc !== webrtcPeer) return;
        const now = performance.now();
        for (const [id, sent] of pendingPings) if (now - sent > 10000) pendingPings.delete(id);
        const id = `${activeSessionId}:${Math.round(now)}`;
        if (sendCommand({ type: 'ping', id }, { allowWhenDisabled: true })) pendingPings.set(id, now);
        if (collecting) return;
        collecting = true;
        try {
            const report = await pc.getStats();
            if (pc !== webrtcPeer) return;
            const { metrics, snapshot } = RemoteCore.summarizeStats(report, statsPrevious);
            statsPrevious = snapshot;
            renderConnectionStats(metrics);
            // Report only measured fields. Loss is a fraction, RTT and jitter are milliseconds.
            const receiverReport = { type: 'receiver_report' };
            for (const key of ['loss', 'rttMs', 'jitterMs']) {
                if (Number.isFinite(metrics[key])) receiverReport[key] = metrics[key];
            }
            if (Object.keys(receiverReport).length > 1) sendCommand(receiverReport, { allowWhenDisabled: true });

        } catch (error) {
            if (window.RC_VERBOSE) console.warn('Connection statistics unavailable', error);
        } finally { collecting = false; }
    }, 1000);
}

async function startWebRTCSession() {
    if (webrtcPeer) return;
    if (!selectedHost || !activeSessionId) throw new Error('No authorized host session');
    const generation = ++rtcSetupGeneration;
    const sessionId = activeSessionId;
    const response = await apiFetch('/api/rtc-config', { cache: 'no-store' });
    if (!response.ok) throw new Error('Could not load connection configuration');
    const config = await response.json();
    if (!Array.isArray(config.iceServers)) throw new Error('Invalid connection configuration');
    if (generation !== rtcSetupGeneration || sessionId !== activeSessionId) return;
    const pc = new RTCPeerConnection({ iceServers: config.iceServers });
    webrtcPeer = pc;
    webrtcReady = false;
    startWebRTCConnectionTimer(pc);
    const streamSettings = applyStoredStreamSettings();
    const channel = pc.createDataChannel('control', { ordered: true });
    const pointer = pc.createDataChannel('pointer', { ordered: false, maxRetransmits: 0 });
    webrtcChannel = channel;
    pointerChannel = pointer;
    const transceiver = pc.addTransceiver('video', { direction: 'recvonly' });
    const codecs = window.RTCRtpReceiver?.getCapabilities?.('video')?.codecs || [];
    const h264 = codecs.filter(codec => codec.mimeType.toLowerCase() === 'video/h264');
    if (h264.length && transceiver.setCodecPreferences) {
        transceiver.setCodecPreferences([...h264, ...codecs.filter(codec => codec.mimeType.toLowerCase() !== 'video/h264')]);
    }
    pc.addTransceiver('audio', { direction: 'recvonly' });
    const remoteVideo = document.getElementById('remoteVideo');
    const updateVideoSize = () => {
        window.dispatchEvent(new Event('resize'));
    };
    remoteVideo.onloadedmetadata = updateVideoSize;
    remoteVideo.onresize = updateVideoSize;
    pc.ontrack = event => {
        if (pc !== webrtcPeer) return;
        if (event.track.kind === 'audio') {
            const audio = document.getElementById('remoteAudio');
            audio.srcObject = new MediaStream([event.track]);
            audio.play().catch(() => showNotice('Enable system audio in Controls to start playback.'));
            return;
        }
        if (event.track.kind === 'video') {
            try { if ('jitterBufferTarget' in event.receiver) event.receiver.jitterBufferTarget = 0; } catch (_) {}
            try { if ('playoutDelayHint' in event.receiver) event.receiver.playoutDelayHint = 0; } catch (_) {}
        }
        if (!remoteMediaStream) remoteMediaStream = new MediaStream();
        if (!remoteMediaStream.getTracks().some(track => track.id === event.track.id)) remoteMediaStream.addTrack(event.track);
        remoteVideo.srcObject = remoteMediaStream;
        remoteVideo.play().catch(() => showNotice('Tap the remote screen to start video.'));
    };
    channel.onopen = () => {
        if (pc !== webrtcPeer) return;
        webrtcReady = true;
        clearWebRTCConnectionTimer();
        showNotice('');
        showScreenView();
        releaseAllInputs();
        sendCommand({ type: 'set_quality_profile', profile: streamSettings.quality });
        sendCommand({ type: 'set_stream_setting', setting: 'fps', value: streamSettings.fps });
        if (streamSettings.bitrateKbps) sendCommand({ type: 'set_bitrate', bitrateKbps: streamSettings.bitrateKbps });
        startConnectionStats(pc);
    };
    channel.onmessage = event => {
        if (pc !== webrtcPeer || typeof event.data !== 'string' || event.data.length > 262144) return;
        try {
            const payload = JSON.parse(event.data);
            if (payload.type === 'screen_info' && payload.width > 0 && payload.height > 0) {
                screenWidth = payload.width;
                screenHeight = payload.height;
                latestHostInfo = payload;
                const details = [`${payload.width} \u00d7 ${payload.height}`, payload.encoder];
                if (Number.isFinite(payload.fps)) details.push(`target ${payload.fps} FPS`);
                if (Number.isFinite(payload.bitrateKbps)) details.push(`target ${(payload.bitrateKbps / 1000).toFixed(1)} Mbps`);
                document.getElementById('hostStreamInfo').textContent = details.filter(Boolean).join(' \u00b7 ');
                updateVideoSize();
            } else if (payload.type === 'cursor') {
                updateNativeCursor(payload);
            } else if (payload.type === 'pong') {
                pendingPings.delete(payload.id);
            } else if (payload.type === 'error') {
                showNotice(String(payload.message || 'The host reported an error.'), 'error');
            }
        } catch (error) {
            if (window.RC_VERBOSE) console.warn('Invalid host message', error);
        }
    };
    channel.onclose = () => {
        if (pc !== webrtcPeer) return;
        releaseAllInputs();
        webrtcReady = false;
        clearInterval(statsTimer);
        if (!retryInProgress && !suppressConnectionOverlay) {
            failWebRTCConnection('Control connection closed.', 'The remote session was interrupted. Retry to reconnect.');
        }
    };
    pointer.onclose = () => {
        pointerSender.clear();
        if (pc === webrtcPeer && webrtcReady && !suppressConnectionOverlay) {
            failWebRTCConnection('Pointer connection closed.', 'The remote session was interrupted. Retry to reconnect.');
        }
    };
    channel.onerror = pointer.onerror = error => {
        if (window.RC_VERBOSE) console.warn('Remote input channel error', error);
    };
    pc.onicecandidate = event => {
        if (pc === webrtcPeer && event.candidate) socket.emit('webrtc_candidate', {
            browser_sid: socket.id, session_id: sessionId, target: 'host', candidate: event.candidate.toJSON(),
        });
    };
    pc.onconnectionstatechange = () => {
        if (pc !== webrtcPeer) return;
        if (pc.connectionState === 'connected') {
            hideConnectionOverlay();
            suppressConnectionOverlay = false;
        } else if (pc.connectionState === 'disconnected') {
            releaseAllInputs();
            showConnectionOverlay('Connection interrupted', 'Waiting for the connection to recover. You can also retry.');
        } else if (pc.connectionState === 'failed') {
            failWebRTCConnection('Connection failed.', 'The connection could not be established. Retry to try again.');
        }
    };
    await pc.setLocalDescription(await pc.createOffer());
    if (pc !== webrtcPeer) return;
    const offer = pc.localDescription.toJSON();
    const offerPayload = { browser_sid: socket.id, session_id: sessionId, offer };
    if (activeSessionKey) {
        offerPayload.auth_tag = await createSdpAuthenticationTag('offer', sessionId, offer.sdp);
        if (pc !== webrtcPeer || sessionId !== activeSessionId) return;
    }
    socket.emit('webrtc_offer', offerPayload);
}

socket.on('webrtc_answer', async data => {
    const pc = webrtcPeer;
    if (!pc || !data || data.browser_sid !== socket.id || data.session_id !== activeSessionId) return;
    try {
        if (activeSessionKey && !await verifySdpAuthenticationTag(
            'answer', data.session_id, data.answer?.sdp, data.auth_tag)) {
            throw new Error('The WebRTC answer did not authenticate.');
        }
        if (pc !== webrtcPeer || data.session_id !== activeSessionId) return;
        await pc.setRemoteDescription(data.answer);
        if (pc !== webrtcPeer) return;
        remoteDescriptionSet = true;
        const candidates = pendingRemoteCandidates;
        pendingRemoteCandidates = [];
        for (const candidate of candidates) {
            if (pc !== webrtcPeer) return;
            await pc.addIceCandidate(candidate).catch(error => {
                if (window.RC_VERBOSE) console.warn('Could not use queued connection candidate', error);
            });
        }
    } catch (error) {
        if (pc === webrtcPeer) failWebRTCConnection('Connection negotiation failed.', error.message || 'The host could not start the video session. Retry to reconnect.');
    }
});

socket.on('webrtc_candidate', data => {
    const pc = webrtcPeer;
    if (!pc || !data || data.browser_sid !== socket.id || data.session_id !== activeSessionId || !data.candidate) return;
    if (!remoteDescriptionSet) {
        if (pendingRemoteCandidates.length < 128) pendingRemoteCandidates.push(data.candidate);
        return;
    }
    pc.addIceCandidate(data.candidate).catch(error => {
        if (window.RC_VERBOSE) console.warn('Could not use connection candidate', error);
    });
});

let screenWidth = 1280, screenHeight = 720;

socket.on('session_ready', async (data) => {
    const statusDiv = getStatusElement();
    try {
        if (!data || data.browser_sid !== socket.id || !data.session_id
            || !selectedHost || data.host_id !== selectedHost) return;
        if (activeSessionId === data.session_id) return;
        if (webrtcPeer) await closeWebRTCConnection();
        activeSessionId = data.session_id;
        clearConnectAttemptTimer();
        statusDiv.className = 'status loading';
        statusDiv.textContent = 'Connecting via WebRTC...';
        await startWebRTCSession();
    } catch (e) {
        console.error('Could not start WebRTC connection', e);
        if (statusDiv) {
            statusDiv.className = 'status error';
            statusDiv.textContent = e.message || 'Error starting WebRTC session';
        }
        retryInProgress = false;
        await failWebRTCConnection('Could not start the connection.', e.message || 'Retry to reconnect.');
    }
});

socket.on('session_denied', (data) => {
    try {
        const isThisBrowser = data && data.browser_sid === socket.id;
        const isThisHost = data && data.host_id && selectedHost && data.host_id === selectedHost;
        if (isThisBrowser || isThisHost) {
            clearConnectAttemptTimer();
            const info = document.getElementById('invitationInfo');
            const message = 'The invitation was rejected or the host owner did not approve the connection.';
            if (info) info.textContent = message;
            showNotice(message, 'error');
        }
    } catch (e) {
        console.error(e);
    }
});

socket.on('session_ended', async (data) => {
    if (!data || !selectedHost || data.host_id !== selectedHost || data.session_id !== activeSessionId) return;
    await closeWebRTCConnection();
    isConnected = false;
    if (data.reason === 'webrtc_failed') {
        const statusDiv = getStatusElement();
        statusDiv.className = 'status error';
        statusDiv.textContent = 'WebRTC connection failed.';
        showConnectionOverlay('Connection failed', 'The connection could not be established. Retry to try again.');
    } else {
        showConnectionOverlay('Host connection lost', 'The connection to the host has been lost. Please retry.');
    }
});

function updateCursorDisplay() {
    if (!isConnected) return;
    const circle = document.getElementById('remoteCursorCircle');
    if (touchInputMode === 'touch' && isMobileTouchSession() && !usingPhysicalMouse) {
        circle.style.display = 'none';
        return;
    }
    const rect = getVideoContentRect();
    if (!rect.width || !rect.height) return;
    const content = document.getElementById('screenContent').getBoundingClientRect();
    const x = (rect.left + lastMouseX * rect.width / screenWidth - content.left) / screenZoom;
    const y = (rect.top + lastMouseY * rect.height / screenHeight - content.top) / screenZoom;
    if (nativeCursor) {
        const scaleX = rect.width / screenWidth / screenZoom;
        const scaleY = rect.height / screenHeight / screenZoom;
        circle.style.width = `${nativeCursor.width * scaleX}px`;
        circle.style.height = `${nativeCursor.height * scaleY}px`;
        circle.style.left = `${x - nativeCursor.hotspotX * scaleX}px`;
        circle.style.top = `${y - nativeCursor.hotspotY * scaleY}px`;
    } else {
        const size = 12 / screenZoom;
        circle.style.width = `${size}px`;
        circle.style.height = `${size}px`;
        circle.style.left = `${x - size / 2}px`;
        circle.style.top = `${y - size / 2}px`;
        circle.style.borderWidth = `${1.5 / screenZoom}px`;
    }
    circle.style.display = 'block';
}

function updateNativeCursor(payload) {
    const validDimensions = Number.isInteger(payload.width) && payload.width > 0 && payload.width <= 512
        && Number.isInteger(payload.height) && payload.height > 0 && payload.height <= 512;
    const validHotspot = Number.isInteger(payload.hotspotX) && Number.isInteger(payload.hotspotY)
        && payload.hotspotX >= 0 && payload.hotspotY >= 0
        && payload.hotspotX < payload.width && payload.hotspotY < payload.height;
    if (!payload.available || !validDimensions || !validHotspot
        || typeof payload.image !== 'string' || payload.image.length > 98304
        || !payload.image.startsWith('data:image/png;base64,')) {
        nativeCursor = null;
        cursorImageGeneration++;
        const cursor = document.getElementById('remoteCursorCircle');
        cursor.classList.remove('native-cursor');
        cursor.style.backgroundImage = '';
        updateCursorDisplay();
        return;
    }

    const generation = ++cursorImageGeneration;
    const image = new Image();
    image.onload = () => {
        if (generation !== cursorImageGeneration) return;
        nativeCursor = {
            width: payload.width,
            height: payload.height,
            hotspotX: payload.hotspotX,
            hotspotY: payload.hotspotY,
        };
        const cursor = document.getElementById('remoteCursorCircle');
        cursor.classList.add('native-cursor');
        cursor.style.backgroundImage = `url("${payload.image}")`;
        updateCursorDisplay();
    };
    image.onerror = () => {
        if (generation !== cursorImageGeneration) return;
        nativeCursor = null;
        const cursor = document.getElementById('remoteCursorCircle');
        cursor.classList.remove('native-cursor');
        cursor.style.backgroundImage = '';
        updateCursorDisplay();
    };
    image.src = payload.image;
}

function getVideoContentRect() {
    const video = document.getElementById('remoteVideo');
    if (!video) return { left: 0, top: 0, width: 0, height: 0, right: 0, bottom: 0 };
    return RemoteCore.videoContentRect(video.getBoundingClientRect(), video.videoWidth || screenWidth, video.videoHeight || screenHeight);
}

function setupMouseEvents() {
    if (mouseSetupDone) return;
    const remoteVideo = document.getElementById('remoteVideo');
    if (!remoteVideo) return;
    mouseSetupDone = true;

    let cachedRect = getVideoContentRect();

    function coordsFromClient(clientX, clientY) {
        return RemoteCore.remotePoint(cachedRect, clientX, clientY, screenWidth, screenHeight);
    }

    function isInsideVideo(clientX, clientY) {
        return clientX >= cachedRect.left && clientX <= cachedRect.right
            && clientY >= cachedRect.top && clientY <= cachedRect.bottom;
    }

    remoteVideo.addEventListener('mouseenter', () => {
        cachedRect = getVideoContentRect();
    });

    remoteVideo.addEventListener('mouseleave', () => {
        remoteVideo.classList.remove('control-cursor');
    });

    remoteVideo.addEventListener('mousemove', (e) => {
        if (!isConnected || directTouch || Date.now() < ignoreMouseUntil) {
            remoteVideo.classList.remove('control-cursor');
            return;
        }
        cachedRect = getVideoContentRect();
        cachedRect.right = cachedRect.left + cachedRect.width;
        cachedRect.bottom = cachedRect.top + cachedRect.height;
        const controlsRemoteContent = cachedRect.width > 0 && cachedRect.height > 0
            && isInsideVideo(e.clientX, e.clientY);
        remoteVideo.classList.toggle('control-cursor', controlsRemoteContent);
        if (!controlsRemoteContent) return;
        usingPhysicalMouse = true;
        const coords = coordsFromClient(e.clientX, e.clientY);
        lastMouseX = coords.screenX;
        lastMouseY = coords.screenY;
        updateCursorDisplay();


        sendCommand({ type: 'mouse_move', x: coords.screenX / screenWidth, y: coords.screenY / screenHeight, normalized: true });
    });

    remoteVideo.addEventListener('mousedown', (e) => {
        if (!isConnected || directTouch || Date.now() < ignoreMouseUntil) return;
        remoteVideo.focus({ preventScroll: true });
        if (remoteVideo.paused) remoteVideo.play().catch(() => {});
        e.preventDefault();
        cachedRect = getVideoContentRect();
        cachedRect.right = cachedRect.left + cachedRect.width;
        cachedRect.bottom = cachedRect.top + cachedRect.height;
        const controlsRemoteContent = cachedRect.width > 0 && cachedRect.height > 0
            && isInsideVideo(e.clientX, e.clientY);
        remoteVideo.classList.toggle('control-cursor', controlsRemoteContent);
        if (!controlsRemoteContent) return;
        usingPhysicalMouse = true;
        const coords = coordsFromClient(e.clientX, e.clientY);
        lastMouseX = coords.screenX;
        lastMouseY = coords.screenY;
        updateCursorDisplay();

        const button = e.button === 0 ? 'left' : e.button === 2 ? 'right' : 'middle';
        sendCommand({ type: 'mouse_down', button, x: coords.screenX / screenWidth, y: coords.screenY / screenHeight, normalized: true });
    });

    window.addEventListener('mouseup', (e) => {
        const releasedButton = e.button === 0 ? 'left' : e.button === 2 ? 'right' : 'middle';
        if (!isConnected || Date.now() < ignoreMouseUntil || !pressedButtons.has(releasedButton)) return;
        e.preventDefault();
        cachedRect = getVideoContentRect();
        cachedRect.right = cachedRect.left + cachedRect.width;
        cachedRect.bottom = cachedRect.top + cachedRect.height;
        if (!cachedRect.width || !cachedRect.height) { releaseAllInputs(); return; }
        const coords = coordsFromClient(e.clientX, e.clientY);
        lastMouseX = coords.screenX;
        lastMouseY = coords.screenY;
        updateCursorDisplay();

        const button = e.button === 0 ? 'left' : e.button === 2 ? 'right' : 'middle';
        sendCommand({ type: 'mouse_up', button, x: coords.screenX / screenWidth, y: coords.screenY / screenHeight, normalized: true });
    });

    remoteVideo.addEventListener('wheel', (e) => {
        e.preventDefault();
        cachedRect = getVideoContentRect();
        cachedRect.right = cachedRect.left + cachedRect.width;
        cachedRect.bottom = cachedRect.top + cachedRect.height;
        if (!isInsideVideo(e.clientX, e.clientY)) return;
        if (!e.deltaY) return;
        const pixels = e.deltaMode === 1 ? e.deltaY * 16 : e.deltaMode === 2 ? e.deltaY * 400 : e.deltaY;
        const clicks = Math.max(-20, Math.min(20, -Math.sign(pixels) * Math.max(1, Math.round(Math.abs(pixels) / 100))));
        sendCommand({ type: 'mouse_scroll', clicks });
    }, { passive: false });

    remoteVideo.addEventListener('contextmenu', (e) => e.preventDefault());

    const screenArea = document.querySelector('.screen-area');
    const screenContent = document.getElementById('screenContent');
    const getMediaLayout = () => {
        if (!screenArea) return null;
        const areaRect = screenArea.getBoundingClientRect();
        const video = document.getElementById('remoteVideo');
        const videoWidth = video?.videoWidth || screenWidth;
        const videoHeight = video?.videoHeight || screenHeight;
        const areaWidth = screenArea.clientWidth || areaRect.width;
        const areaHeight = screenArea.clientHeight || areaRect.height;
        if (!areaWidth || !areaHeight || !videoWidth || !videoHeight) return null;
        const scale = Math.min(areaWidth / videoWidth, areaHeight / videoHeight);
        return {
            width: videoWidth * scale,
            height: videoHeight * scale,
            left: (areaWidth - videoWidth * scale) / 2,
            top: (areaHeight - videoHeight * scale) / 2,
            areaWidth,
            areaHeight
        };
    };
    const applyScreenTransform = () => {
        if (!screenContent) return;
        const media = getMediaLayout();
        if (!media) return;
        const scaledWidth = media.width * screenZoom;
        const scaledHeight = media.height * screenZoom;
        const centeredOffsetX = (media.areaWidth - scaledWidth) / 2 - media.left * screenZoom;
        const centeredOffsetY = (media.areaHeight - scaledHeight) / 2 - media.top * screenZoom;
        if (scaledWidth <= media.areaWidth) {
            screenOffsetX = centeredOffsetX;
        } else {
            const minOffsetX = media.areaWidth - (media.left + media.width) * screenZoom;
            const maxOffsetX = -media.left * screenZoom;
            screenOffsetX = Math.max(minOffsetX, Math.min(maxOffsetX, screenOffsetX));
        }
        if (scaledHeight <= media.areaHeight) {
            screenOffsetY = centeredOffsetY;
        } else {
            const minOffsetY = media.areaHeight - (media.top + media.height) * screenZoom;
            const maxOffsetY = -media.top * screenZoom;
            screenOffsetY = Math.max(minOffsetY, Math.min(maxOffsetY, screenOffsetY));
        }
        screenContent.style.transformOrigin = '0 0';
        screenContent.style.transform = `translate3d(${screenOffsetX}px, ${screenOffsetY}px, 0) scale(${screenZoom})`;
    };
    const ensureCursorVisible = () => {
        const media = getMediaLayout();
        if (!media) return;
        const offset = RemoteCore.centeredViewportOffset(
            media,
            lastMouseX / Math.max(1, screenWidth),
            lastMouseY / Math.max(1, screenHeight),
            screenZoom);
        screenOffsetX = offset.x;
        screenOffsetY = offset.y;
        applyScreenTransform();
    };
    window.addEventListener('resize', () => {
        applyScreenTransform();
        if (touchInputMode === 'touchpad') ensureCursorVisible();
        updateCursorDisplay();
    });
    if (window.visualViewport) {
        visualViewport.addEventListener('resize', () => {
            applyScreenTransform();
            if (touchInputMode === 'touchpad') ensureCursorVisible();
            updateCursorDisplay();
        });
    }
    const pinchDistance = (touches) => {
        const first = touches[0];
        const second = touches[1];
        return Math.hypot(second.clientX - first.clientX, second.clientY - first.clientY);
    };
    const updateMultiTouchGesture = (event) => {
        if (!pinchGesture || event.touches.length < 2 || !screenContent) return;
        const first = event.touches[0];
        const second = event.touches[1];
        const midpointX = (first.clientX + second.clientX) / 2;
        const midpointY = (first.clientY + second.clientY) / 2;
        const distance = pinchDistance(event.touches);
        pinchGesture.mode = RemoteCore.classifyTwoFingerMode(
            pinchGesture.mode,
            pinchGesture.startDistance,
            distance,
            pinchGesture.startMidpointX,
            pinchGesture.startMidpointY,
            midpointX,
            midpointY);
        if (!pinchGesture.mode) return;
        pinchGesture.moved = true;
        pinchGesture.twoFingerTap = false;
        if (pinchGesture.mode === 'scroll') {
            const deltaY = midpointY - pinchGesture.lastMidpointY;
            pinchGesture.lastMidpointX = midpointX;
            pinchGesture.lastMidpointY = midpointY;
            const clicks = RemoteCore.touchScrollClicks(deltaY);
            if (Math.abs(clicks) > 0.001) sendCommand({ type: 'mouse_scroll', clicks });
            return;
        }
        const areaRect = screenArea.getBoundingClientRect();
        const nextZoom = Math.max(1, Math.min(20, pinchGesture.startZoom * distance / pinchGesture.startDistance));
        const localX = (pinchGesture.startMidpointX - areaRect.left - pinchGesture.startOffsetX) / pinchGesture.startZoom;
        const localY = (pinchGesture.startMidpointY - areaRect.top - pinchGesture.startOffsetY) / pinchGesture.startZoom;
        screenZoom = nextZoom;
        screenOffsetX = pinchGesture.startOffsetX + (midpointX - pinchGesture.startMidpointX) - localX * (screenZoom - pinchGesture.startZoom);
        screenOffsetY = pinchGesture.startOffsetY + (midpointY - pinchGesture.startMidpointY) - localY * (screenZoom - pinchGesture.startZoom);
        applyScreenTransform();
        updateCursorDisplay();
        if (touchInputMode === 'touchpad') ensureCursorVisible();
    };
    const finishTouchpadGesture = (event) => {
        if (!isMobileTouchSession() || !touchGesture) return;
        event.preventDefault();
        const gesture = touchGesture;
        touchGesture = null;
        if (touchpadHold) {
            releaseTouchpadHold(!gesture.moved);
            return;
        }
        if (touchInputMode !== 'touchpad' || gesture.moved) return;
        const elapsed = performance.now() - gesture.startedAt;
        if (elapsed > TAP_MAX_MS) return;
        const holdX = lastMouseX;
        const holdY = lastMouseY;
        sendCommand({ type: 'mouse_down', button: 'left', x: holdX / screenWidth, y: holdY / screenHeight, normalized: true });
        touchpadHold = { timer: setTimeout(() => releaseTouchpadHold(false), 250) };
    };

    if (screenArea) screenArea.addEventListener('touchstart', (event) => {
        if (!isConnected || !isMobileTouchSession() || event.touches.length < 1) return;
        event.preventDefault();
        ignoreMouseUntil = Date.now() + 500;
        usingPhysicalMouse = false;
        updateCursorDisplay();
        if (event.touches.length >= 2) {
            // A second finger hands the gesture to the existing pinch/scroll recognizer.
            finishDirectTouch(true);
            if (touchpadHold) releaseTouchpadHold(false);
            touchGesture = null;
            pinchGesture = {
                startDistance: Math.max(1, pinchDistance(event.touches)),
                startedAt: performance.now(),
                moved: false,
                twoFingerTap: true,
                startZoom: screenZoom,
                startOffsetX: screenOffsetX,
                startOffsetY: screenOffsetY,
                startMidpointX: (event.touches[0].clientX + event.touches[1].clientX) / 2,
                startMidpointY: (event.touches[0].clientY + event.touches[1].clientY) / 2,
                lastMidpointX: (event.touches[0].clientX + event.touches[1].clientX) / 2,
                lastMidpointY: (event.touches[0].clientY + event.touches[1].clientY) / 2,
                mode: null,
            };
            return;
        }
        if (pinchGesture) return;
        const touch = event.touches[0];
        if (touchInputMode === 'touch') {
            cachedRect = getVideoContentRect();
            if (directTouch || !isInsideVideo(touch.clientX, touch.clientY)) return;
            const contact = RemoteCore.touchContact(cachedRect, touch, screenWidth, screenHeight);
            if (contact && sendCommand({ type: 'touch_down', ...contact })) {
                directTouch = { ...contact, downSeq: pointerSender.sequence };
                lastMouseX = contact.x * (screenWidth - 1);
                lastMouseY = contact.y * (screenHeight - 1);
            }
            return;
        }
        if (touchpadHold) {
            if (touchpadHold.timer) clearTimeout(touchpadHold.timer);
            touchpadHold.timer = null;
        }
        touchGesture = { lastX: touch.clientX, lastY: touch.clientY, startedAt: performance.now(), moved: false };
    }, { passive: false });

    if (screenArea) screenArea.addEventListener('touchmove', (event) => {
        if (!isConnected || !isMobileTouchSession() || event.touches.length < 1) return;
        event.preventDefault();
        ignoreMouseUntil = Date.now() + 500;
        if (pinchGesture) {
            updateMultiTouchGesture(event);
            return;
        }
        const touch = event.touches[0];
        if (touchInputMode === 'touch') {
            if (!directTouch || touch.identifier !== directTouch.pointerId || event.touches.length !== 1) {
                finishDirectTouch(true);
                return;
            }
            const contact = RemoteCore.touchContact(getVideoContentRect(), touch, screenWidth, screenHeight);
            if (!contact) return;
            directTouch = { ...contact, downSeq: directTouch.downSeq };
            lastMouseX = contact.x * (screenWidth - 1);
            lastMouseY = contact.y * (screenHeight - 1);
            sendCommand({ type: 'touch_move', ...directTouch });
            return;
        }
        if (!touchGesture) return;
        const deltaX = touch.clientX - touchGesture.lastX;
        const deltaY = touch.clientY - touchGesture.lastY;
        if (deltaX || deltaY) touchGesture.moved = true;
        touchGesture.lastX = touch.clientX;
        touchGesture.lastY = touch.clientY;
        const areaRect = screenArea.getBoundingClientRect();
        const remoteDiagonal = Math.hypot(screenWidth, screenHeight);
        const touchDiagonal = Math.max(1, Math.hypot(areaRect.width, areaRect.height));
        const scale = RemoteCore.touchpadPointerScale(
            remoteDiagonal, touchDiagonal, screenZoom, TOUCHPAD_SENSITIVITY);
        lastMouseX = Math.max(0, Math.min(screenWidth - 1, lastMouseX + deltaX * scale));
        lastMouseY = Math.max(0, Math.min(screenHeight - 1, lastMouseY + deltaY * scale));
        sendCommand({ type: 'mouse_move', x: lastMouseX / screenWidth, y: lastMouseY / screenHeight, normalized: true });
        updateCursorDisplay();
        ensureCursorVisible();
    }, { passive: false });

    if (screenArea) screenArea.addEventListener('touchend', (event) => {
        ignoreMouseUntil = Date.now() + 500;
        if (directTouch) {
            event.preventDefault();
            const end = Array.from(event.changedTouches || []).find(t => t.identifier === directTouch.pointerId);
            if (end || !event.touches.length) finishDirectTouch(false, end);
            return;
        }
        if (pinchGesture) {
            event.preventDefault();
            if (event.touches.length === 0) {
                const gesture = pinchGesture;
                pinchGesture = null;
                if (gesture.twoFingerTap
                    && !gesture.moved
                    && performance.now() - gesture.startedAt <= TAP_MAX_MS) {
                    sendCommand({
                        type: 'mouse_click',
                        button: 'right',
                        x: lastMouseX / Math.max(1, screenWidth),
                        y: lastMouseY / Math.max(1, screenHeight),
                        normalized: true
                    });
                }
            }
            return;
        }
        finishTouchpadGesture(event);
    }, { passive: false });
    if (screenArea) screenArea.addEventListener('touchcancel', (event) => {
        ignoreMouseUntil = Date.now() + 500;
        if (directTouch) {
            event.preventDefault();
            finishDirectTouch(true);
            return;
        }
        if (pinchGesture) {
            event.preventDefault();
            pinchGesture = null;
            return;
        }
        touchGesture = null;
        releaseTouchpadHold(false);
    }, { passive: false });
}

function setupKeyboardInput() {
    setupDesktopKeyboard();
    setupVirtualKeyboard();
}

function setupDesktopKeyboard() {
    const input = document.getElementById('keyboardInput');
    if (!input || input.dataset.setup) return;
    input.dataset.setup = 'true';
    const isVirtualKeyTarget = target => Boolean(target.closest?.('.virtual-key'));
    const isDirectInputTarget = target => target === input || target === document.getElementById('remoteVideo');
    const isRemoteTarget = target => isDirectInputTarget(target) || isVirtualKeyTarget(target);
    document.addEventListener('keydown', event => {
        if (!isConnected || !isDirectInputTarget(event.target) || event.isComposing) return;
        // Virtual keyboards use input/composition events; physical keys retain their position and modifiers.
        if (!event.code || event.code === 'Unidentified') {
            if (event.key === 'Backspace' || event.key === 'Enter') {
                event.preventDefault();
                sendKey(event.key === 'Enter' ? 'return' : 'backspace');
            }
            return;
        }
        // Let a paste reach the local text field, then send its complete text once.
        if (event.target === input && event.code === 'KeyV' && (event.ctrlKey || event.metaKey)) return;
        event.preventDefault();
        if (!pressedKeys.has(event.code) && sendCommand({ type: 'key_down', code: event.code })) pressedKeys.add(event.code);
    });
    document.addEventListener('keyup', event => {
        if (!pressedKeys.has(event.code)) return;
        event.preventDefault();
        sendCommand({ type: 'key_up', code: event.code }, { allowWhenDisabled: true });
        pressedKeys.delete(event.code);
    });
    input.addEventListener('input', event => {
        if (event.isComposing) return;
        if (input.value) sendCommand({ type: 'write', text: input.value });
        input.value = '';
    });
    input.addEventListener('compositionend', () => {
        if (input.value) sendCommand({ type: 'write', text: input.value });
        input.value = '';
    });
    input.addEventListener('paste', event => {
        event.preventDefault();
        releaseAllInputs();
        const text = (event.clipboardData || window.clipboardData)?.getData('text');
        if (text) sendCommand({ type: 'write', text });
        input.value = '';
    });
    document.addEventListener('focusin', event => {
        if (!isRemoteTarget(event.target) && pressedKeys.size) releaseAllInputs();
    });
}

const VIRTUAL_MODIFIERS = new Set([
    'ControlLeft', 'ControlRight', 'AltLeft', 'AltRight', 'ShiftLeft', 'ShiftRight', 'MetaLeft', 'MetaRight',
]);

let virtualKeyboardFnLayer = false;

const VIRTUAL_KEYBOARD_LAYOUTS = {
    standard: [
        {
            className: 'keyboard-main',
            rows: [
                [['Backquote', '`', 1, '~'], ['Digit1', '1', 1, '!'], ['Digit2', '2', 1, '@'],
                    ['Digit3', '3', 1, '#'], ['Digit4', '4', 1, '$'], ['Digit5', '5', 1, '%'],
                    ['Digit6', '6', 1, '^'], ['Digit7', '7', 1, '&'], ['Digit8', '8', 1, '*'],
                    ['Digit9', '9', 1, '('], ['Digit0', '0', 1, ')'], ['Minus', '-', 1, '_'],
                    ['Equal', '=', 1, '+'], ['Backspace', '⌫', 1.4]],
                [['Tab', '⇥', 1.4], ['KeyQ', 'q'], ['KeyW', 'w'], ['KeyE', 'e'], ['KeyR', 'r'],
                    ['KeyT', 't'], ['KeyY', 'y'], ['KeyU', 'u'], ['KeyI', 'i'], ['KeyO', 'o'],
                    ['KeyP', 'p'], ['BracketLeft', '[', 1, '{'], ['BracketRight', ']', 1, '}'],
                    ['Backslash', '\\', 1, '|']],
                [['KeyA', 'a'], ['KeyS', 's'], ['KeyD', 'd'], ['KeyF', 'f'], ['KeyG', 'g'],
                    ['KeyH', 'h'], ['KeyJ', 'j'], ['KeyK', 'k'], ['KeyL', 'l'],
                    ['Semicolon', ';', 1, ':'], ['Quote', "'", 1, '"'], ['Enter', '↵', 1.5]],
                [['ShiftLeft', '⇧', 1.7], ['KeyZ', 'z'], ['KeyX', 'x'], ['KeyC', 'c'], ['KeyV', 'v'],
                    ['KeyB', 'b'], ['KeyN', 'n'], ['KeyM', 'm'], ['Comma', ',', 1, '<'],
                    ['Period', '.', 1, '>'], ['Slash', '/', 1, '?'], ['ShiftRight', '⇧', 1.7]],
            ],
        },
    ],
    fn: [
        {
            className: 'keyboard-functions',
            columns: 5,
            rows: [
                [['Escape', 'Esc'], ['F1', 'F1'], ['F2', 'F2'], ['F3', 'F3'], ['F4', 'F4']],
                [['PrintScreen', 'PrtSc'], ['F5', 'F5'], ['F6', 'F6'], ['F7', 'F7'], ['F8', 'F8']],
                [['ScrollLock', 'ScrLk'], ['F9', 'F9'], ['F10', 'F10'], ['F11', 'F11'], ['F12', 'F12']],
                [['Spacer', '', 2], ['Pause', 'Pause'], ['Spacer', '', 2]],
            ],
        },
        {
            className: 'keyboard-numpad',
            columns: 4,
            rows: [
                [['NumLock', 'Num'], ['NumpadDivide', '/'], ['NumpadMultiply', '*'], ['NumpadSubtract', '-']],
                [['Numpad7', '7'], ['Numpad8', '8'], ['Numpad9', '9'], ['NumpadAdd', '+']],
                [['Numpad4', '4'], ['Numpad5', '5'], ['Numpad6', '6'], ['NumpadEnter', '↵']],
                [['Numpad1', '1'], ['Numpad2', '2'], ['Numpad3', '3']],
                [['Numpad0', '0', 2], ['NumpadDecimal', '.']],
            ],
        },
        {
            className: 'keyboard-navigation',
            columns: 3,
            rows: [
                [['Insert', 'Ins'], ['Home', 'Home'], ['PageUp', 'PgUp']],
                [['Delete', 'Del'], ['End', 'End'], ['PageDown', 'PgDn']],
                [['Spacer', ''], ['ArrowUp', '↑'], ['Spacer', '']],
                [['ArrowLeft', '←'], ['ArrowDown', '↓'], ['ArrowRight', '→']],
            ],
        },
    ],
};

const VIRTUAL_KEYBOARD_BOTTOM_ROW = [
    ['Fn', 'Fn', 1.15], ['ControlLeft', 'Ctrl', 1.15], ['MetaLeft', 'Win', 1.05],
    ['AltLeft', 'Alt', 1], ['Space', 'Space', 3.8], ['AltRight', 'Alt', 1],
    ['MetaRight', 'Win', 1.05], ['ControlRight', 'Ctrl', 1.15],
];

const VIRTUAL_SHIFT_LABELS = new Map([
    ['KeyA', 'A'], ['KeyB', 'B'], ['KeyC', 'C'], ['KeyD', 'D'], ['KeyE', 'E'],
    ['KeyF', 'F'], ['KeyG', 'G'], ['KeyH', 'H'], ['KeyI', 'I'], ['KeyJ', 'J'],
    ['KeyK', 'K'], ['KeyL', 'L'], ['KeyM', 'M'], ['KeyN', 'N'], ['KeyO', 'O'],
    ['KeyP', 'P'], ['KeyQ', 'Q'], ['KeyR', 'R'], ['KeyS', 'S'], ['KeyT', 'T'],
    ['KeyU', 'U'], ['KeyV', 'V'], ['KeyW', 'W'], ['KeyX', 'X'], ['KeyY', 'Y'], ['KeyZ', 'Z'],
]);

function setupVirtualKeyboard() {
    const keyboard = document.getElementById('virtualKeyboard');
    if (!keyboard || keyboard.childElementCount) return;
    renderVirtualKeyboard();
}

function renderVirtualKeyboard() {
    const keyboard = document.getElementById('virtualKeyboard');
    if (!keyboard) return;
    keyboard.replaceChildren();
    keyboard.classList.toggle('fn-layer', virtualKeyboardFnLayer);
    for (const block of VIRTUAL_KEYBOARD_LAYOUTS[virtualKeyboardFnLayer ? 'fn' : 'standard']) {
        const section = document.createElement('div');
        section.className = `virtual-keyboard-block ${block.className}`;
        if (block.columns) section.style.setProperty('--keyboard-columns', block.columns);
        for (const row of block.rows) {
            const rowElement = document.createElement('div');
            rowElement.className = 'virtual-keyboard-row';
            row.forEach(key => rowElement.append(createVirtualKey(key)));
            section.append(rowElement);
        }
        keyboard.append(section);
    }
    const bottomRow = document.createElement('div');
    bottomRow.className = 'virtual-keyboard-row keyboard-bottom-row';
    VIRTUAL_KEYBOARD_BOTTOM_ROW.forEach(key => bottomRow.append(createVirtualKey(key)));
    keyboard.append(bottomRow);
    updateVirtualKeyLabels();
}

function createVirtualKey([code, label, units = 1, shiftedLabel = '']) {
    if (code === 'Spacer') {
        const spacer = document.createElement('span');
        spacer.className = 'virtual-key-spacer';
        spacer.setAttribute('aria-hidden', 'true');
        spacer.style.setProperty('--key-units', units);
        return spacer;
    }
    const button = document.createElement('button');
    button.type = 'button';
    button.className = 'virtual-key';
    if (VIRTUAL_MODIFIERS.has(code)) button.classList.add('modifier-key');
    if (code === 'ShiftLeft' || code === 'ShiftRight') button.classList.add('shift-key');
    if (code === 'Fn') button.classList.add('fn-key');
    button.dataset.code = code;
    button.dataset.label = label;
    if (shiftedLabel) button.dataset.shiftLabel = shiftedLabel;
    button.style.setProperty('--key-units', units);
    button.textContent = label;
    button.setAttribute('aria-label', `${label} key${VIRTUAL_MODIFIERS.has(code) || code === 'Fn' ? ', toggle' : ''}`);
    button.setAttribute('aria-pressed', 'false');
    button.addEventListener('click', event => {
        if (code === 'Fn') {
            virtualKeyboardFnLayer = !virtualKeyboardFnLayer;
            renderVirtualKeyboard();
            document.querySelector('#virtualKeyboard .fn-key')?.focus();
            return;
        }
        pressVirtualKey(code, event.currentTarget);
    });
    return button;
}

function updateVirtualKeyLabels() {
    const shifted = pressedKeys.has('ShiftLeft') || pressedKeys.has('ShiftRight');
    document.querySelectorAll('.virtual-keyboard .virtual-key').forEach(button => {
        const label = shifted
            ? button.dataset.shiftLabel || VIRTUAL_SHIFT_LABELS.get(button.dataset.code) || button.dataset.label
            : button.dataset.label;
        button.textContent = label;
        const modifier = VIRTUAL_MODIFIERS.has(button.dataset.code);
        button.setAttribute('aria-label', `${label} key${modifier ? ', toggle modifier' : ''}`);
        const active = VIRTUAL_MODIFIERS.has(button.dataset.code) && pressedKeys.has(button.dataset.code);
        button.classList.toggle('active', active);
        button.setAttribute('aria-pressed', String(active));
    });
    document.querySelectorAll('.virtual-key.fn-key').forEach(button => {
        button.classList.toggle('active', virtualKeyboardFnLayer);
        button.setAttribute('aria-pressed', String(virtualKeyboardFnLayer));
        button.setAttribute('aria-label', `Fn key, ${virtualKeyboardFnLayer ? 'return to' : 'show'} ${virtualKeyboardFnLayer ? 'standard' : 'extended'} keyboard`);
    });
}

function pressVirtualKey(code, button) {
    if (!isConnected || !webrtcReady) return;
    if (!VIRTUAL_MODIFIERS.has(code)) {
        sendKey(code);
        return;
    }
    const active = pressedKeys.has(code);
    if (sendCommand({ type: active ? 'key_up' : 'key_down', code })) {
        if (active) pressedKeys.delete(code);
        else pressedKeys.add(code);
        updateVirtualModifierButtons();
    }
}

function updateVirtualModifierButtons() {
    updateVirtualKeyLabels();
    const releaseButton = document.getElementById('releaseVirtualModifiersButton');
    if (releaseButton)
        releaseButton.hidden = !document.querySelector('.virtual-key.modifier-key.active');
}

function releaseVirtualKeyboardModifiers() {
    let changed = false;
    for (const code of VIRTUAL_MODIFIERS) {
        if (!pressedKeys.has(code)) continue;
        sendCommand({ type: 'key_up', code }, { allowWhenDisabled: true });
        pressedKeys.delete(code);
        changed = true;
    }
    if (changed) updateVirtualModifierButtons();
}

function releaseAllInputs() {
    finishDirectTouch(true);
    pointerSender.clear();
    pressedKeys.clear();
    pressedButtons.clear();
    if (touchpadHold?.timer) clearTimeout(touchpadHold.timer);
    touchpadHold = null;
    touchGesture = null;
    pinchGesture = null;
    updateVirtualModifierButtons();
    const channel = webrtcChannel;
    if (channel?.readyState === 'open') {
        try {
            if (channel.bufferedAmount > 65536) { webrtcPeer?.close(); return; }
            channel.send(JSON.stringify({ type: 'release_all', seq: pointerSender.watermark() }));
        } catch (_) { webrtcPeer?.close(); }
    }
}

window.addEventListener('blur', releaseAllInputs);
window.addEventListener('pagehide', releaseAllInputs);
document.addEventListener('visibilitychange', () => { if (document.hidden) releaseAllInputs(); });
socket.on('disconnect', () => {
    const hadSession = Boolean(activeSessionId || webrtcPeer);
    closeWebRTCConnection();
    if (hadSession && !suppressConnectionOverlay) showConnectionOverlay('Relay connection lost', 'Reconnect to the relay, then retry your remote session.');
});

function sendKey(key) { sendCommand({ type: 'key_press', key }); }

function updateTransmissionToggle(id, label, enabled) {
    const button = document.getElementById(id);
    if (!button) return;
    button.classList.toggle('active', enabled);
    button.setAttribute('aria-pressed', String(enabled));
    button.textContent = `${label}: ${enabled ? 'On' : 'Off'}`;
}

function toggleHostDataSending() {
    if (hostDataSendingEnabled) finishDirectTouch(true);
    hostDataSendingEnabled = !hostDataSendingEnabled;
    updateTransmissionToggle('hostDataToggle', 'Host data', hostDataSendingEnabled);
    sendCommand({ type: 'set_host_data_sending', enabled: hostDataSendingEnabled }, { allowWhenDisabled: true });
}

function toggleClientDataSending() {
    if (clientDataSendingEnabled) releaseAllInputs();
    clientDataSendingEnabled = !clientDataSendingEnabled;
    updateTransmissionToggle('clientDataToggle', 'Client commands', clientDataSendingEnabled);
}

function toggleAudio() {
    const audio = document.getElementById('remoteAudio');
    audio.muted = !audio.muted;
    updateTransmissionToggle('audioToggle', 'System audio', !audio.muted);
    audio.play().catch(() => showNotice('Tap System audio again to enable playback.'));
}

function sendCommand(cmd, options = {}) {
    if (!clientDataSendingEnabled && !options.allowWhenDisabled) return false;
    if (!webrtcReady) return false;
    if (cmd.type === 'mouse_move' || cmd.type === 'touch_move') return pointerSender.send(cmd);
    const channel = webrtcChannel;
    if (!channel || channel.readyState !== 'open') return false;
    if (['mouse_down', 'mouse_up', 'mouse_click', 'touch_down', 'touch_up', 'touch_cancel', 'touch_release'].includes(cmd.type))
        cmd = { ...cmd, seq: pointerSender.watermark() };
    const message = JSON.stringify(cmd);
    if (message.length > 16384) {
        showNotice('Send text in smaller chunks (up to 16 KB).', 'error');
        return false;
    }
    if (channel.bufferedAmount + message.length > 65536) {
        pointerSender.clear();
        releaseAllInputs();
        failWebRTCConnection('Remote input is congested.', 'The session was stopped to release held keys and buttons. Retry to reconnect.');
        return false;
    }
    try {
        channel.send(message);
        if (cmd.type === 'mouse_down') pressedButtons.add(cmd.button);
        if (cmd.type === 'mouse_up') pressedButtons.delete(cmd.button);
        return true;
    } catch (_) {
        releaseAllInputs();
        return false;
    }
}

function setQualityProfile(profile) {
    const settings = getStoredStreamSettings();
    settings.quality = QUALITY_PROFILES.includes(profile) ? profile : 'medium';
    settings.bitrateKbps = 0;
    document.getElementById('bitrateSelect').value = '0';
    saveStreamSettings(settings);
    document.querySelectorAll('[data-quality]').forEach(button => {
        button.classList.toggle('active', button.dataset.quality === settings.quality);
    });
    sendCommand({ type: 'set_quality_profile', profile: settings.quality });
}

function setStreamSetting(setting, value) {
    const settings = getStoredStreamSettings();
    if (setting === 'fps') {
        settings.fps = [15, 30, 60].includes(Number(value)) ? Number(value) : 30;
        value = settings.fps;
        saveStreamSettings(settings);
    }
    sendCommand({ type: 'set_stream_setting', setting, value });
}

function setBitrate(value) {
    const settings = getStoredStreamSettings();
    settings.bitrateKbps = [1000, 2500, 5000, 10000, 20000].includes(Number(value)) ? Number(value) : 0;
    saveStreamSettings(settings);
    if (settings.bitrateKbps) sendCommand({ type: 'set_bitrate', bitrateKbps: settings.bitrateKbps });
    else sendCommand({ type: 'set_quality_profile', profile: settings.quality });
}

window.addEventListener('resize', updateCursorDisplay);

function showScreenView() {
    isConnected = true;
    switchMainView('screen');
    resetControlPanels();
    lastMouseX = Math.round(screenWidth / 2);
    lastMouseY = Math.round(screenHeight / 2);
    updateCursorDisplay();

    const qualitySection = document.getElementById('qualitySection');
    if (qualitySection) qualitySection.style.display = 'block';
    const touchModeBtn = document.getElementById('touchModeBtn');
    if (touchModeBtn) {
        touchModeBtn.hidden = !isMobileTouchSession();
        touchModeBtn.style.display = isMobileTouchSession() ? '' : 'none';
    }

    const rp = document.getElementById('rightPanel');
    if (rp) rp.classList.add('collapsed');
    const bottomPanel = document.getElementById('bottomPanel');
    if (bottomPanel && isMobileTouchSession()) {
        bottomPanel.classList.remove('is-open');
        bottomPanel.setAttribute('aria-hidden', 'true');
    }
    updateHeaderWidth();
    setupKeyboardInput();
}

function disconnectAndBack() {
    const endedSessionId = activeSessionId;
    connectAttemptId++;
    clearConnectAttemptTimer();
    invitationSubmitting = false;
    selectedHost = null;
    retryInProgress = false;
    suppressConnectionOverlay = false;
    closeWebRTCConnection();
    try {
        apiFetch('/api/disconnect', {
            method: 'POST',
            headers: { 'Content-Type': 'application/json' },
            body: JSON.stringify({ socket_id: socket.id, session_id: endedSessionId })
        }).catch(() => { });
    } catch (e) { }
    isConnected = false;
    retryInvitation = null;
    retryPassword = '';
    activeSessionKey = null;
    const invitationButton = document.getElementById('invitationConnectButton');
    if (invitationButton) invitationButton.disabled = false;
    const invitationInfo = document.getElementById('invitationInfo');
    if (invitationInfo) invitationInfo.textContent = '';
    const hostPassword = document.getElementById('hostPassword');
    if (hostPassword) hostPassword.value = '';
    hideConnectionOverlay();
    switchMainView('connect');
    showNotice('', 'info');
}

function switchMainView(targetView) {
    const connectView = document.getElementById('view-connect');
    const screenView = document.getElementById('view-screen');
    const connectHeader = document.querySelector('.connect-header');
    const screenHeader = document.getElementById('screenHeader');
    const incomingView = targetView === 'screen' ? screenView : connectView;
    const outgoingView = targetView === 'screen' ? connectView : screenView;
    if (!incomingView || !outgoingView || incomingView === outgoingView) return;

    document.body.classList.toggle('screen-active', targetView === 'screen');
    if (connectHeader) connectHeader.setAttribute('aria-hidden', String(targetView === 'screen'));
    if (screenHeader) screenHeader.setAttribute('aria-hidden', String(targetView !== 'screen'));

    clearTimeout(viewSwitchTimer);
    incomingView.style.display = 'block';
    incomingView.classList.remove('view-leaving');
    outgoingView.classList.remove('view-entering');
    incomingView.classList.add('view-visible', 'view-entering');
    outgoingView.classList.add('view-visible');

    requestAnimationFrame(() => {
        outgoingView.classList.add('view-leaving');
        incomingView.classList.remove('view-entering');
        if (targetView === 'connect') {
        }
    });

    viewSwitchTimer = setTimeout(() => {
        outgoingView.style.display = 'none';
        outgoingView.classList.remove('view-visible', 'view-leaving');
    }, 320);
}

function toggleControls() {
    const rp = document.getElementById('rightPanel');
    if (!rp) return;
    rp.classList.toggle('collapsed');
}

function toggleKeyboardPanel() {
    const panel = document.getElementById('bottomPanel');
    if (!panel) return;
    const isOpen = panel.classList.toggle('is-open');
    panel.setAttribute('aria-hidden', String(!isOpen));
}

function showKeyboardPanelTab(tabName) {
    const buttons = document.querySelectorAll('.panel-toolbar button');
    const tabs = document.querySelectorAll('.panel-tab');
    const targetTab = document.getElementById(`panel-${tabName}`);
    const currentTab = document.querySelector('.panel-tab.active');
    if (!targetTab || targetTab === currentTab) return;

    clearTimeout(keyboardTabSwitchTimer);
    buttons.forEach(btn => btn.classList.toggle('active', btn.dataset.tab === tabName));
    const releaseModifiers = document.getElementById('releaseVirtualModifiersButton');
    if (releaseModifiers) {
        const hasLatchedModifier = Array.from(VIRTUAL_MODIFIERS).some(code => pressedKeys.has(code));
        releaseModifiers.hidden = tabName !== 'keyboard' || !hasLatchedModifier;
    }
    if (currentTab) currentTab.classList.remove('active');
    tabs.forEach(tab => tab.setAttribute('aria-hidden', String(tab !== targetTab)));

    keyboardTabSwitchTimer = setTimeout(() => {
        targetTab.classList.add('active');
    }, 100);
}

function toggleTouchModePanel() {
    const touchModeBtn = document.getElementById('touchModeBtn');
    if (!touchModeBtn) return;
    const mobileControlMode = document.getElementById("mobileControlMode");
    if (!mobileControlMode) return;
    const open = !touchModeBtn.classList.contains('active');
    touchModeBtn.classList.toggle('active', open);
    mobileControlMode.style.display = open ? 'flex' : 'none';
    mobileControlMode.setAttribute('aria-hidden', String(!open));
}

function closeTouchModePanel(event) {
    if (event && event.target !== event.currentTarget) return;
    const touchModeBtn = document.getElementById('touchModeBtn');
    const mobileControlMode = document.getElementById('mobileControlMode');
    touchModeBtn?.classList.remove('active');
    if (mobileControlMode) {
        mobileControlMode.style.display = 'none';
        mobileControlMode.setAttribute('aria-hidden', 'true');
    }
}

function togglePanel(btn = null) {
    if (!btn || btn.disabled) return;
    const rp = document.getElementById('screenHeader');
    if (!rp) return;
    rp.classList.toggle('collapsed');
    updateHeaderWidth();
    if (btn) {
        btn.disabled = true;
        setTimeout(() => {
            btn.disabled = false;
        }, 300);
    }
}

function updateHeaderWidth() {
    const header = document.getElementById('screenHeader');
    const headerEl = document.getElementById('headerEl');
    const hideBtn = document.getElementById('hide-panel-btn');
    if (!header || !headerEl) return;

    if (header.classList.contains('collapsed')) {
        header.style.setProperty('--header-width', '40px');
        return;
    }

    const contentWidth = headerEl.scrollWidth;
    const hideBtnWidth = hideBtn ? Math.max(40, hideBtn.getBoundingClientRect().width || parseFloat(getComputedStyle(hideBtn).width) || 40) : 40;
    const viewportWidth = window.innerWidth;
    const totalHeaderWidth = contentWidth + hideBtnWidth;
    const maxWidth = Math.max(0, Math.min(totalHeaderWidth, viewportWidth));
    header.style.setProperty('--header-width', `${maxWidth}px`);
}

let isFullscreen = false;
function toggleFullscreen() {
    isFullscreen = !isFullscreen;
    const btn = document.querySelector('.fullscreen-btn');
    if (btn) btn.innerHTML = isFullscreen ? '<i class="fa fa-compress"></i><t>Minimize</t>' : '<i class="fa fa-expand"></i><t>Fullscreen</t>';
    if (isFullscreen) { document.documentElement.requestFullscreen().catch(() => { }); } else { if (document.fullscreenElement) { document.exitFullscreen(); } }
}

document.addEventListener('keydown', (e) => {
    if (e.key !== 'Escape') return;
    const touchModePanel = document.getElementById('mobileControlMode');
    if (touchModePanel?.getAttribute('aria-hidden') === 'false') {
        closeTouchModePanel();
    } else if (isFullscreen) {
        toggleFullscreen();
    }
});

window.addEventListener('beforeunload', (e) => {
    releaseAllInputs();
    try {
        if (isConnected) {
            apiFetch('/api/disconnect', {
                method: 'POST',
                headers: { 'Content-Type': 'application/json' },
                body: JSON.stringify({ socket_id: socket.id, session_id: activeSessionId }),
                keepalive: true
            }).catch(() => { });
        }
    } catch (ex) { }
});

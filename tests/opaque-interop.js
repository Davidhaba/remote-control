import { client, ready } from '/static/vendor/opaque-1.1.0.js';

const output = document.getElementById('test-results');
const assert = (condition, message) => {
    if (!condition) throw new Error(message);
};
const server = async (value) => {
    const response = await fetch('/opaque', {
        method: 'POST',
        headers: { 'Content-Type': 'application/json' },
        body: JSON.stringify(value),
    });
    const result = await response.json();
    if (!response.ok || result.error) throw new Error(`${value.op}: ${result.error || 'OPAQUE helper request failed'}`);
    return result;
};
const mutate = (value) => value.slice(0, 8) + (value[8] === 'A' ? 'B' : 'A') + value.slice(9);

try {
    await ready;
    const password = 'a randomly generated invitation secret';
    const userIdentifier = 'interop-test-grant';
    const keyStretching = { 'argon2id-custom': { iterations: 3, memory: 65536, parallelism: 4 } };
    const serverSetup = (await server({ op: 'createSetup' })).serverSetup;
    const rustPublicKey = (await server({ op: 'getPublicKey', serverSetup })).serverStaticPublicKey;
    assert(rustPublicKey.length > 0, 'Rust helper did not produce a host public key');

    const registration = await server({
        op: 'createInvitation',
        serverSetup,
        userIdentifier,
        password,
    });

    const login = client.startLogin({ password });
    const loginResponse = await server({
        op: 'startLogin',
        serverSetup,
        registrationRecord: registration.registrationRecord,
        startLoginRequest: login.startLoginRequest,
        userIdentifier,
    });
    const clientFinish = client.finishLogin({
        clientLoginState: login.clientLoginState,
        loginResponse: loginResponse.loginResponse,
        password,
        keyStretching,
    });
    assert(clientFinish, 'Browser rejected the correct password');
    assert(clientFinish.serverStaticPublicKey === rustPublicKey, 'Browser and Rust host public keys differ');
    const serverFinish = await server({
        op: 'finishLogin',
        serverLoginState: loginResponse.serverLoginState,
        finishLoginRequest: clientFinish.finishLoginRequest,
    });
    assert(serverFinish.sessionKey === clientFinish.sessionKey, 'Browser and Rust session keys differ');

    const wrongPassword = client.finishLogin({
        clientLoginState: login.clientLoginState,
        loginResponse: loginResponse.loginResponse,
        password: 'a different invitation secret',
        keyStretching,
    });
    assert(!wrongPassword, 'Browser accepted a wrong password');

    let tamperedProofRejected = false;
    try {
        await server({
            op: 'finishLogin',
            serverLoginState: loginResponse.serverLoginState,
            finishLoginRequest: mutate(clientFinish.finishLoginRequest),
        });
    } catch {
        tamperedProofRejected = true;
    }
    assert(tamperedProofRejected, 'Rust helper accepted a tampered login proof');
    output.textContent = JSON.stringify([{ name: 'browser/native OPAQUE interoperability', passed: true }]);
} catch (error) {
    output.textContent = JSON.stringify([{ name: 'browser/native OPAQUE interoperability', passed: false, error: error.message }]);
}

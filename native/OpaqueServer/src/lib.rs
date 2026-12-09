use argon2::{Algorithm, Argon2, ParamsBuilder, Version};
use base64::{engine::general_purpose::URL_SAFE_NO_PAD, Engine as _};
use generic_array::{ArrayLength, GenericArray};
use opaque_ke::ciphersuite::CipherSuite;
use opaque_ke::errors::{InternalError, ProtocolError};
use opaque_ke::ksf::Ksf;
use opaque_ke::rand::rngs::OsRng;
use opaque_ke::{
    CredentialFinalization, CredentialRequest, Identifiers, RegistrationRequest,
    RegistrationUpload, ServerLogin, ServerLoginParameters, ServerRegistration, ServerSetup,
};
use serde::Deserialize;
use serde_json::{json, Value};

const MAX_REQUEST_LENGTH: usize = 128 * 1024;
const MAX_FIELD_LENGTH: usize = 64 * 1024;
const ARGON_MEMORY_KIB: u32 = 1 << 16;
const ARGON_ITERATIONS: u32 = 3;
const ARGON_PARALLELISM: u32 = 4;

struct DefaultCipherSuite;

impl CipherSuite for DefaultCipherSuite {
    type OprfCs = opaque_ke::Ristretto255;
    type KeyExchange = opaque_ke::TripleDh<opaque_ke::Ristretto255, sha2::Sha512>;
    type Ksf = CustomKsf;
}

struct CustomKsf {
    argon: Argon2<'static>,
}

impl Default for CustomKsf {
    fn default() -> Self {
        let mut builder = ParamsBuilder::default();
        builder
            .t_cost(ARGON_ITERATIONS)
            .m_cost(ARGON_MEMORY_KIB)
            .p_cost(ARGON_PARALLELISM);
        let params = builder
            .build()
            .expect("fixed Argon2id parameters are valid");
        Self {
            argon: Argon2::new(Algorithm::Argon2id, Version::V0x13, params),
        }
    }
}

impl Ksf for CustomKsf {
    fn hash<L: ArrayLength<u8>>(
        &self,
        input: GenericArray<u8, L>,
    ) -> Result<GenericArray<u8, L>, InternalError> {
        let mut output = GenericArray::default();
        self.argon
            .hash_password_into(&input, &[0; argon2::RECOMMENDED_SALT_LEN], &mut output)
            .map_err(|_| InternalError::KsfError)?;
        Ok(output)
    }
}

#[derive(Deserialize)]
#[serde(tag = "op")]
enum Request {
    #[serde(rename = "createSetup")]
    CreateSetup,
    #[serde(rename = "getPublicKey")]
    GetPublicKey {
        #[serde(rename = "serverSetup")]
        server_setup: String,
    },
    #[serde(rename = "createInvitation")]
    CreateInvitation {
        #[serde(rename = "serverSetup")]
        server_setup: String,
        #[serde(rename = "userIdentifier")]
        user_identifier: String,
        password: String,
    },
    #[serde(rename = "createRegistrationResponse")]
    CreateRegistrationResponse {
        #[serde(rename = "serverSetup")]
        server_setup: String,
        #[serde(rename = "userIdentifier")]
        user_identifier: String,
        #[serde(rename = "registrationRequest")]
        registration_request: String,
    },
    #[serde(rename = "finishRegistration")]
    FinishRegistration {
        #[serde(rename = "registrationUpload")]
        registration_upload: String,
    },
    #[serde(rename = "startLogin")]
    StartLogin {
        #[serde(rename = "serverSetup")]
        server_setup: String,
        #[serde(rename = "registrationRecord")]
        registration_record: String,
        #[serde(rename = "startLoginRequest")]
        start_login_request: String,
        #[serde(rename = "userIdentifier")]
        user_identifier: String,
        #[serde(default)]
        identifiers: Option<RequestIdentifiers>,
    },
    #[serde(rename = "finishLogin")]
    FinishLogin {
        #[serde(rename = "serverLoginState")]
        server_login_state: String,
        #[serde(rename = "finishLoginRequest")]
        finish_login_request: String,
        #[serde(default)]
        identifiers: Option<RequestIdentifiers>,
    },
}

#[derive(Deserialize)]
struct RequestIdentifiers {
    client: Option<String>,
    server: Option<String>,
}

impl RequestIdentifiers {
    fn as_opaque(&self) -> Identifiers<'_> {
        Identifiers {
            client: self.client.as_deref().map(str::as_bytes),
            server: self.server.as_deref().map(str::as_bytes),
        }
    }
}

fn decode(value: &str) -> Result<Vec<u8>, ProtocolError> {
    if value.len() > MAX_FIELD_LENGTH {
        return Err(ProtocolError::SerializationError);
    }
    URL_SAFE_NO_PAD
        .decode(value)
        .map_err(|_| ProtocolError::SerializationError)
}

fn decode_setup(value: &str) -> Result<ServerSetup<DefaultCipherSuite>, ProtocolError> {
    ServerSetup::deserialize(&decode(value)?)
}

fn encode(value: impl AsRef<[u8]>) -> String {
    URL_SAFE_NO_PAD.encode(value)
}

fn perform(request: Request) -> Result<Value, ProtocolError> {
    match request {
        Request::CreateSetup => {
            let mut rng = OsRng;
            let setup = ServerSetup::<DefaultCipherSuite>::new(&mut rng);
            Ok(json!({ "serverSetup": encode(setup.serialize()) }))
        }
        Request::GetPublicKey { server_setup } => {
            let setup = decode_setup(&server_setup)?;
            Ok(json!({ "serverStaticPublicKey": encode(setup.keypair().public().serialize()) }))
        }
        Request::CreateInvitation {
            server_setup,
            user_identifier,
            password,
        } => {
            if password.is_empty() || password.len() > MAX_FIELD_LENGTH {
                return Err(ProtocolError::SerializationError);
            }
            let setup = decode_setup(&server_setup)?;
            let mut rng = OsRng;
            let client = opaque_ke::ClientRegistration::<DefaultCipherSuite>::start(
                &mut rng,
                password.as_bytes(),
            )?;
            let registration = ServerRegistration::<DefaultCipherSuite>::start(
                &setup,
                client.message,
                user_identifier.as_bytes(),
            )?;
            let upload = client.state.finish(
                &mut rng,
                password.as_bytes(),
                registration.message,
                opaque_ke::ClientRegistrationFinishParameters::default(),
            )?;
            let record = ServerRegistration::<DefaultCipherSuite>::finish(upload.message);
            Ok(json!({ "registrationRecord": encode(record.serialize()) }))
        }
        Request::CreateRegistrationResponse {
            server_setup,
            user_identifier,
            registration_request,
        } => {
            let setup = decode_setup(&server_setup)?;
            let message = ServerRegistration::<DefaultCipherSuite>::start(
                &setup,
                RegistrationRequest::deserialize(&decode(&registration_request)?)?,
                user_identifier.as_bytes(),
            )?;
            Ok(json!({ "registrationResponse": encode(message.message.serialize()) }))
        }
        Request::FinishRegistration {
            registration_upload,
        } => {
            let upload = RegistrationUpload::<DefaultCipherSuite>::deserialize(&decode(
                &registration_upload,
            )?)?;
            let record = ServerRegistration::<DefaultCipherSuite>::finish(upload);
            Ok(json!({ "registrationRecord": encode(record.serialize()) }))
        }
        Request::StartLogin {
            server_setup,
            registration_record,
            start_login_request,
            user_identifier,
            identifiers,
        } => {
            let setup = decode_setup(&server_setup)?;
            let record = ServerRegistration::<DefaultCipherSuite>::deserialize(&decode(
                &registration_record,
            )?)?;
            let request = CredentialRequest::deserialize(&decode(&start_login_request)?)?;
            let mut rng = OsRng;
            let params = ServerLoginParameters {
                context: None,
                identifiers: identifiers
                    .as_ref()
                    .map(RequestIdentifiers::as_opaque)
                    .unwrap_or_default(),
            };
            let login = ServerLogin::start(
                &mut rng,
                &setup,
                Some(record),
                request,
                user_identifier.as_bytes(),
                params,
            )?;
            Ok(json!({
                "serverLoginState": encode(login.state.serialize()),
                "loginResponse": encode(login.message.serialize()),
            }))
        }
        Request::FinishLogin {
            server_login_state,
            finish_login_request,
            identifiers,
        } => {
            let state =
                ServerLogin::<DefaultCipherSuite>::deserialize(&decode(&server_login_state)?)?;
            let finalization =
                CredentialFinalization::deserialize(&decode(&finish_login_request)?)?;
            let params = ServerLoginParameters {
                context: None,
                identifiers: identifiers
                    .as_ref()
                    .map(RequestIdentifiers::as_opaque)
                    .unwrap_or_default(),
            };
            let result = state.finish(finalization, params)?;
            Ok(json!({ "sessionKey": encode(result.session_key) }))
        }
    }
}

pub fn handle(line: &str) -> Result<String, ()> {
    if line.len() > MAX_REQUEST_LENGTH {
        return Err(());
    }
    let request: Request = serde_json::from_str(line).map_err(|_| ())?;
    let result = perform(request).map_err(|_| ())?;
    serde_json::to_string(&result).map_err(|_| ())
}

#[cfg(test)]
mod tests {
    use super::*;
    use opaque_ke::{
        ClientLogin, ClientLoginFinishParameters, ClientRegistration,
        ClientRegistrationFinishParameters, CredentialResponse, RegistrationResponse,
    };

    fn request(value: Value) -> Value {
        let response = handle(&value.to_string()).expect("valid OPAQUE request");
        serde_json::from_str(&response).expect("OPAQUE response is JSON")
    }

    #[test]
    fn server_setup_key_and_registration_are_serialized_for_the_browser_client() {
        let setup = request(json!({ "op": "createSetup" }))["serverSetup"]
            .as_str()
            .unwrap()
            .to_owned();
        let key = request(json!({ "op": "getPublicKey", "serverSetup": setup }))
            ["serverStaticPublicKey"]
            .as_str()
            .unwrap()
            .to_owned();
        assert!(!key.is_empty());

        let password = b"high-entropy-invitation-secret";
        let identifier = "grant-id";
        let mut client_rng = OsRng;
        let client =
            ClientRegistration::<DefaultCipherSuite>::start(&mut client_rng, password).unwrap();
        let registration_response = request(json!({
            "op": "createRegistrationResponse",
            "serverSetup": setup,
            "userIdentifier": identifier,
            "registrationRequest": encode(client.message.serialize()),
        }));
        let finish = client
            .state
            .finish(
                &mut client_rng,
                password,
                RegistrationResponse::deserialize(
                    &decode(
                        registration_response["registrationResponse"]
                            .as_str()
                            .unwrap(),
                    )
                    .unwrap(),
                )
                .unwrap(),
                ClientRegistrationFinishParameters::default(),
            )
            .unwrap();
        let record = request(json!({
            "op": "finishRegistration",
            "registrationUpload": encode(finish.message.serialize()),
        }))["registrationRecord"]
            .as_str()
            .unwrap()
            .to_owned();

        let client_login =
            ClientLogin::<DefaultCipherSuite>::start(&mut client_rng, password).unwrap();
        let login = request(json!({
            "op": "startLogin",
            "serverSetup": setup,
            "registrationRecord": record,
            "startLoginRequest": encode(client_login.message.serialize()),
            "userIdentifier": identifier,
        }));
        let client_finish = client_login
            .state
            .finish(
                &mut client_rng,
                password,
                CredentialResponse::deserialize(
                    &decode(login["loginResponse"].as_str().unwrap()).unwrap(),
                )
                .unwrap(),
                ClientLoginFinishParameters::default(),
            )
            .unwrap();
        let server_finish = request(json!({
            "op": "finishLogin",
            "serverLoginState": login["serverLoginState"],
            "finishLoginRequest": encode(client_finish.message.serialize()),
        }));
        assert_eq!(
            server_finish["sessionKey"],
            encode(client_finish.session_key)
        );
    }

    #[test]
    fn rejects_malformed_and_oversized_requests() {
        assert!(handle("not json").is_err());
        assert!(handle(&" ".repeat(MAX_REQUEST_LENGTH + 1)).is_err());
        assert!(handle(r#"{"op":"getPublicKey","serverSetup":"not-base64"}"#).is_err());
    }

    #[test]
    fn host_created_invitation_authenticates_only_with_its_secret() {
        let setup = request(json!({ "op": "createSetup" }))["serverSetup"]
            .as_str()
            .unwrap()
            .to_owned();
        let password = "generated-invitation-secret";
        let identifier = "invitation-id";
        let record = request(json!({
            "op": "createInvitation",
            "serverSetup": setup,
            "userIdentifier": identifier,
            "password": password,
        }))["registrationRecord"]
            .as_str()
            .unwrap()
            .to_owned();
        let mut rng = OsRng;
        let client =
            ClientLogin::<DefaultCipherSuite>::start(&mut rng, password.as_bytes()).unwrap();
        let login = request(json!({
            "op": "startLogin",
            "serverSetup": setup,
            "registrationRecord": record,
            "startLoginRequest": encode(client.message.serialize()),
            "userIdentifier": identifier,
        }));
        let finish = client
            .state
            .finish(
                &mut rng,
                password.as_bytes(),
                CredentialResponse::deserialize(
                    &decode(login["loginResponse"].as_str().unwrap()).unwrap(),
                )
                .unwrap(),
                ClientLoginFinishParameters::default(),
            )
            .unwrap();
        let result = request(json!({
            "op": "finishLogin",
            "serverLoginState": login["serverLoginState"],
            "finishLoginRequest": encode(finish.message.serialize()),
        }));
        assert_eq!(result["sessionKey"], encode(finish.session_key));

        assert!(handle(
            &json!({
                "op": "createInvitation",
                "serverSetup": setup,
                "userIdentifier": identifier,
                "password": "",
            })
            .to_string()
        )
        .is_err());
    }
}

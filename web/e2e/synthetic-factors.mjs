// Synthetic authenticator apps and passkeys, each with the credential that Keycloak stores for it, so
// that a check can seed a person with one and then give any answer, wrong ones included. No device
// and no browser takes part.
import { createHash, generateKeyPairSync, randomBytes, sign } from "node:crypto";
import { totp } from "./identity-sign-in.mjs";

export const stepLength = 30_000;
const sha256 = (value) => createHash("sha256").update(value).digest();

/** An authenticator app whose codes near the present all differ, so that each names its step. */
export const newAuthenticator = (now) => {
  const present = Math.floor(now / stepLength);
  const steps = Array.from({ length: 11 }, (_, index) => present - 3 + index);
  for (;;) {
    const secret = randomBytes(20).toString("hex");
    const codes = steps.map((step) => totp(secret, step));
    if (new Set(codes).size === codes.length) {
      return {
        code: (step) => totp(secret, step),
        wrongCode: ["000000", "111111", ...Array.from({ length: 10 }, (_, n) => `22222${n}`)].find(
          (code) => !codes.includes(code),
        ),
        credential: {
          type: "otp",
          userLabel: "Synthetic authenticator",
          secretData: JSON.stringify({ value: secret }),
          credentialData: JSON.stringify({
            subType: "totp",
            digits: 6,
            counter: 0,
            period: 30,
            algorithm: "HmacSHA1",
          }),
        },
      };
    }
  }
};

/** A passkey that can also give answers no real device would. Like a synced one, it counts nothing. */
export const newPasskey = () => {
  const { privateKey, publicKey } = generateKeyPairSync("ec", { namedCurve: "P-256" });
  const { x, y } = publicKey.export({ format: "jwk" });
  const id = randomBytes(32);
  // The COSE form of an ES256 key: five entries, the last two being its coordinates.
  const cose = Buffer.concat([
    Buffer.from("a5010203262001215820", "hex"),
    Buffer.from(x, "base64url"),
    Buffer.from("225820", "hex"),
    Buffer.from(y, "base64url"),
  ]);
  return {
    id: id.toString("base64url"),
    credential: {
      type: "webauthn-passwordless",
      userLabel: "Synthetic passkey",
      secretData: "{}",
      credentialData: JSON.stringify({
        aaguid: "00000000-0000-0000-0000-000000000000",
        // Keycloak reads this one as plain base64 and would skip the characters of base64url.
        credentialId: id.toString("base64"),
        counter: 0,
        credentialPublicKey: cose.toString("base64url"),
        attestationStatementFormat: "none",
        transports: [],
      }),
    },
    answer: ({ challenge, rpId }, person, { origin, verified = true }) => {
      const client = Buffer.from(
        JSON.stringify({ type: "webauthn.get", challenge, origin, crossOrigin: false }),
      );
      // The person was present (1) and verified (4); then the signature counter.
      const flags = Buffer.from([verified ? 5 : 1, 0, 0, 0, 0]);
      const authenticator = Buffer.concat([sha256(rpId), flags]);
      const signature = sign("sha256", Buffer.concat([authenticator, sha256(client)]), privateKey);
      return {
        credentialId: id.toString("base64url"),
        clientDataJSON: client.toString("base64url"),
        authenticatorData: authenticator.toString("base64url"),
        signature: signature.toString("base64url"),
        userHandle: Buffer.from(person.id).toString("base64url"),
      };
    },
  };
};

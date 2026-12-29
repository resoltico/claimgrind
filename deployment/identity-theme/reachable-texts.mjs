// Which of the provider's texts a person in this realm can be shown. check-texts.mjs requires each of
// them in every language. A page or text that is in doubt counts as reachable.

// The pages that the realm's flow and required actions lead to (identity-realm.mjs, reset-sign-in.mjs).
export const pages = [
  // Signing in.
  "login",
  "webauthn-authenticate",
  "login-otp",
  "login-recovery-authn-code-input",
  "select-authenticator",
  // What a new or reset account is asked for. reset-sign-in.mjs --create gives no email or name.
  "login-update-password",
  "login-config-totp",
  "webauthn-register",
  "webauthn-error",
  "login-update-profile",
  // Removing a factor on the provider's account page.
  "delete-credential",
  // Ends and faults. A timeout has no page of its own.
  "login-page-expired",
  "logout-confirm",
  "info",
  "error",
];

// The provider's other pages, by the setting that keeps people from them.
export const otherPages = {
  "nobody can register": ["register"],
  "nobody can reset a password or authenticator app": ["login-reset-password", "login-reset-otp"],
  "only if an operator sets it by hand": ["login-verify-email"],
  "the action is disabled": [
    "update-email",
    "terms",
    "delete-account-confirm",
    "login-recovery-authn-code-config",
  ],
  "the realm has no other identity provider": [
    "login-idp-link-confirm",
    "login-idp-link-confirm-override",
    "login-idp-link-email",
    "idp-review-user-profile",
    "link-idp-action",
  ],
  "organizations are not switched on": ["select-organization"],
  "no client asks for consent": ["login-oauth-grant"],
  "no client may start a device sign-in": ["login-oauth2-device-verify-user-code"],
  "the flow has no such step": [
    "login-username",
    "login-password",
    "login-passkeys-conditional-authenticate",
    "login-x509-info",
  ],
  "no client uses this way": [
    "code",
    "frontchannel-logout",
    "login-oid4vp",
    "oid4vc-credential-offer",
    "saml-post-form",
  ],
};

// Texts that a reachable page names but does not show, by the condition that hides them.
export const hiddenTexts = {
  "nobody can register": ["doRegister", "noAccount"],
  "people sign in with a user name, not an email address": ["usernameOrEmail"],
  "the realm remembers nobody": ["rememberMe"],
  "nobody can reset a password": ["doForgotPassword"],
  "organizations are not switched on": ["doSwitchOrganization"],
  "the realm has no other identity provider": ["orLabel", "signInWithProvider"],
  "authenticator codes go by time": ["loginTotpCounter"],
  "the realm offers no passkey in the user name's suggestions": [
    "passkey-unsupported-browser-text",
  ],
  "no reachable page has a field to copy from": [
    "code-clipboard-label",
    "code-copy-failure",
    "code-copy-label",
    "code-copy-success",
  ],
  "the provider sends no links by email": ["proceedWithAction"],
};

// Texts that a page chooses while it is shown. The key is the expression in the page. An empty list
// says that the texts stand elsewhere in this file or that the page never gets that far.
export const computedTexts = {
  "${authenticationSelection.displayName}": [
    "auth-username-password-form-display-name",
    "otp-display-name",
    "password-display-name",
    "recovery-authn-codes-display-name",
    "webauthn-passwordless-display-name",
  ],
  "${authenticationSelection.helpText}": [
    "auth-username-password-form-help-text",
    "otp-help-text",
    "password-help-text",
    "recovery-authn-codes-help-text",
    "webauthn-passwordless-help-text",
  ],
  nameProperty: ["bluetooth", "internal", "nfc", "unknown", "usb"],
  "loginTotp.": ["loginTotp.totp"],
  // In namesEverywhere.
  app: [],
  // Whoever calls the button passes the text's name, which counts there.
  label: [],
  // One of raisedTexts.
  "${messageHeader}": [],
  // The provider sends no links by email.
  "requiredAction.${reqActionItem}": [],
  // The realm has no other identity provider.
  'useGrid?then("identity-provider-login-label-divider", "orLabel"': [],
  // The realm keeps Keycloak's own profile: its one group has no fields, so its title is not shown,
  // and no field has annotations.
  groupDisplayHeader: [],
  groupDisplayDescription: [],
  "attribute.annotations.inputHelperTextBefore": [],
  "attribute.annotations.inputHelperTextAfter": [],
  "attribute.annotations.inputTypePlaceholder": [],
  "attribute.annotations.inputOptionLabels[option]!option": [],
  "attribute.annotations.inputOptionLabelsI18nPrefix + '.' + option": [],
  "attribute.displayName!''": ["email", "firstName", "lastName", "username"],
};

// Texts that Keycloak's code raises, by where it does so.
export const raisedTexts = {
  "a password, a code or an account that is not accepted": [
    "accountDisabledMessage",
    "accountPermanentlyDisabledMessage",
    "accountPermanentlyDisabledMessageTotp",
    "accountTemporarilyDisabledMessage",
    "accountTemporarilyDisabledMessageTotp",
    "invalidTotpMessage",
    "invalidUserMessage",
    "recovery-codes-error-invalid",
  ],
  "a sign-in that went stale, or that another one replaced": [
    "alreadyLoggedIn",
    "cookieNotFoundMessage",
    "credentialSetupRequired",
    "differentUserAuthenticated",
    "expiredActionMessage",
    "expiredActionTokenNoSessionMessage",
    "expiredActionTokenSessionExistsMessage",
    "expiredCodeMessage",
    "invalidCodeMessage",
    "loginTimeout",
    "sessionNotActiveMessage",
  ],
  "an address that ClaimGrind did not make, or a changed client or realm": [
    "acrNotFulfilled",
    "clientDisabledMessage",
    "clientNotFoundMessage",
    "displayUnsupported",
    "httpsRequiredMessage",
    "invalidParameterMessage",
    "invalidRedirectUriMessage",
    "invalidRequestMessage",
    "loginRequesterNotEnabledMessage",
    "missingParameterMessage",
    "pageNotFound",
    "realmNotEnabledMessage",
    "registrationNotAllowedMessage",
    "resetCredentialNotAllowedMessage",
    "unknownLoginRequesterMessage",
  ],
  "a fault of the provider": ["internalServerError", "unexpectedErrorHandlingRequestMessage"],
  "signing out": ["failedLogout", "successLogout"],
  "a required action": [
    "accountPasswordUpdatedMessage",
    "accountUpdatedMessage",
    "accountUpdatedTitle",
    "configureTotpMessage",
    "missingTotpDeviceNameMessage",
    "missingTotpMessage",
    "resetPasswordMessage",
    "updatePasswordMessage",
    "updateProfileMessage",
  ],
  "the realm's password policy": [
    "invalidPasswordHistoryMessage",
    "invalidPasswordMaxLengthMessage",
    "invalidPasswordMinLengthMessage",
    "invalidPasswordNotEmailMessage",
    "invalidPasswordNotUsernameMessage",
    "missingPasswordMessage",
    "notMatchPasswordMessage",
  ],
  "the email address and name of a new account": [
    "emailExistsMessage",
    "error-invalid-email",
    "error-invalid-length",
    "error-invalid-length-too-long",
    "error-invalid-length-too-short",
    "error-non-ascii-email",
    "error-non-ascii-local-part-email",
    "error-person-name-invalid-character",
    "error-user-attribute-read-only",
    "error-user-attribute-required",
    "error-username-invalid-character",
    "missingEmailMessage",
    "missingUsernameMessage",
    "readOnlyUsernameMessage",
    "usernameExistsMessage",
  ],
  // Not those about a kind or make of security key, which the realm does not restrict.
  "using or adding a passkey": [
    "webauthn-error-api-get",
    "webauthn-error-api-invalid-state",
    "webauthn-error-api-not-allowed",
    "webauthn-error-api-security",
    "webauthn-error-auth-verification",
    "webauthn-error-bad-challenge",
    "webauthn-error-bad-origin",
    "webauthn-error-bad-rpid",
    "webauthn-error-bad-signature",
    "webauthn-error-different-user",
    "webauthn-error-duplicated-device",
    "webauthn-error-register-verification",
    "webauthn-error-registration",
    "webauthn-error-user-not-found",
    "webauthn-error-user-not-present",
    "webauthn-error-user-not-verified",
  ],
};

// Names that are the same in every language, so that the English file is enough.
export const namesEverywhere = [
  "totpAppFreeOTPName",
  "totpAppGoogleName",
  "totpAppMicrosoftAuthenticatorName",
];

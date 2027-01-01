// Which texts of the provider's account page a person in this realm can be shown. check-texts.mjs
// requires each of them in every language. A part or text that is in doubt counts as reachable.

// The parts of the page that a person can open. The names are those of Keycloak's source files.
export const parts = [
  "account-security/DeviceActivity.tsx",
  "account-security/SigningIn.tsx",
  "applications/Applications.tsx",
  "personal-info/PersonalInfo.tsx",
  "root/Header.tsx",
  "root/PageNav.tsx",
  "root/Root.tsx",
  "utils/useAccountAlerts.ts",
];

// The page's other parts that have texts, by the setting that keeps people from them.
export const otherParts = {
  "the realm has no other identity provider": [
    "account-security/AccountRow.tsx",
    "account-security/LinkedAccounts.tsx",
    "account-security/LinkedAccountsToolbar.tsx",
  ],
  "the realm does not let people see groups": ["groups/Groups.tsx"],
  "organizations are not switched on": ["organizations/Organizations.tsx"],
  "the realm does not let people share resources": [
    "resources/EditTheResource.tsx",
    "resources/PermissionRequest.tsx",
    "resources/ResourceToolbar.tsx",
    "resources/Resources.tsx",
    "resources/ResourcesTab.tsx",
    "resources/ShareTheResource.tsx",
    "resources/SharedWith.tsx",
  ],
  "the image has no verifiable credentials": [
    "verifiable-credentials/CredentialRow.tsx",
    "verifiable-credentials/IssuedCredentialsModal.tsx",
    "verifiable-credentials/UserAttributesDialog.tsx",
    "verifiable-credentials/VerifiableCredentials.tsx",
  ],
};

// The entries of the page's menu that are switched off, by Keycloak's name for the switch.
export const hiddenMenu = [
  "isLinkedAccountsEnabled",
  "isMyResourcesEnabled",
  "isOid4VciEnabled",
  "isViewGroupsEnabled",
  "isViewOrganizationsEnabled",
];

// Texts that a reachable part names but does not show, by the condition that hides them.
export const hiddenTexts = {
  "the action is disabled": ["deleteAccount", "deleteAccountWarning", "updateEmail"],
  "no client asks for consent": [
    "accessGrantedOn",
    "hasAccessTo",
    "infoMessage",
    "privacyPolicy",
    "removeAccess",
    "removeConsentError",
    "removeConsentSuccess",
    "removeModalMessage",
    "termsOfService",
    "thirdPartyApp",
  ],
  "no client may have offline access": ["offlineAccess"],
};

// Texts that a part chooses while it is shown. The key is the expression in its source. An empty list
// says that the texts stand elsewhere in this file, or that the value is a name and not a text.
export const computedTexts = {
  // Whoever adds a factor names it, and a password has no name of its own.
  "credential.userLabel": [],
  "credential.type as TFuncKey": ["password"],
  "category as TFuncKey": ["basic-authentication", "passwordless", "two-factor"],
  // The operator's code is used up by the sign-in that opens the page, so it has no entry here.
  "container.displayName as TFuncKey": [
    "otp-display-name",
    "password-display-name",
    "webauthn-passwordless-display-name",
  ],
  "container.helptext as TFuncKey": [
    "otp-help-text",
    "password-help-text",
    "webauthn-passwordless-help-text",
  ],
  "`${container.type}-display-name` as TFuncKey": [],
  // What Keycloak says about a passkey. Only recovery codes have a message or a warning.
  "prop.key": ["webauthn-transports"],
  "credMetadata.infoMessage.key": [],
  "credMetadata.warningMessageTitle.key": [],
  "credMetadata.warningMessageDescription.key": [],
  // Clients. Only Keycloak's own has a name that is a text.
  "client.clientName": ["client_account-console"],
  "application.clientName || application.clientId": [],
  "environment.referrerName": [],
  "scope.name as TFuncKey": [],
  // The names of the profile's fields, and one of raisedTexts for what is wrong with them.
  "key as TFuncKey": ["email", "firstName", "lastName", "username"],
  key: [],
  // In content.json, which the check reads.
  "menuItem.label": [],
  // Whoever reports the error names the text, which counts there.
  messageKey: [],
};

// Texts that Keycloak's code raises, by where it does so.
export const raisedTexts = {
  "a changed email address or name": [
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
  "a sign-in that the provider refuses to the page": [
    "access_denied",
    "account_selection_required",
    "consent_required",
    "interaction_required",
    "invalid_request",
    "invalid_request_object",
    "invalid_request_uri",
    "invalid_scope",
    "login_required",
    "registration_not_supported",
    "request_not_supported",
    "request_uri_not_supported",
    "server_error",
    "temporarily_unavailable",
    "unauthorized_client",
    "unsupported_response_type",
  ],
};

// Texts named by the library that Keycloak's pages share. It comes without its sources, so the check
// knows only that the library names them.
export const libraryTexts = [
  "avatar",
  "defaultLocale",
  "fullName",
  "general",
  "jumpToSection",
  "selectALocale",
  "selectOne",
  "signOut",
  "somethingWentWrong",
  "somethingWentWrongDescription",
  "tryAgain",
  "unknownUser",
];

// Texts that the library names and this page does not show, by the reason.
export const hiddenLibraryTexts = {
  "no field of the profile takes several values": ["addMultivaluedLabel"],
  "only tables and lists on the page's other parts have it": ["add", "refresh"],
  "the page leaves out the link to itself": ["manageAccount"],
};

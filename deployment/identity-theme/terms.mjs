// The words that the provider's pages share with ClaimGrind and its documentation. `appCode` is what
// each of `appCodeTexts` must say; the other patterns name what a text must not say.

// Only the operator's code has its name: the code of an authenticator app is another one.
const operatorCodeTexts = [
  "auth-recovery-code-header",
  "auth-recovery-code-prompt",
  "recovery-authn-codes-display-name",
  "recovery-authn-codes-help-text",
  "recovery-codes-error-invalid",
];

// The code of an authenticator app has one name, which says that the app shows it.
const appCodeTexts = [
  "accountPermanentlyDisabledMessageTotp",
  "accountTemporarilyDisabledMessageTotp",
  "authenticatorCode",
  "invalidTotpMessage",
  "loginOtpOneTime",
  "loginTotpStep3",
  "missingTotpMessage",
  "otp-help-text",
];

export const terms = {
  operatorCodeTexts,
  appCodeTexts,
  en: {
    appCode: /authenticator code/iu,
    operatorCode: /one[- ]time (?:code|password)/iu,
    otherSignIn: /\blog(?:ged|ging)?[ -]?(?:in|out)\b/iu,
  },
  lv: {
    appCode: /autentifikācijas lietotnes kod/iu,
    operatorCode: /vienreiz/iu,
    otherSignIn: /piesl[eē][gdz]|atslēgties|atteikties no/iu,
  },
  ar: {
    appCode: /رمز تطبيق المصادقة/u,
    operatorCode: /لمرة واحدة|الاستخدام الواحد/u,
    otherPasskey: /مفتاح (?:ال)?أمان|مفاتيح (?:ال)?أمان/u,
  },
  de: {
    appCode: /authenticator-code/iu,
    operatorCode: /einmal(?:code|kennwort|passwort)|one-time/iu,
    otherSignIn: /\blog(?:in|out)\b/iu,
  },
  es: {
    appCode: /código de la aplicación de autenticación/iu,
    operatorCode: /un solo uso|código único/iu,
    otherPasskey: /passkey/iu,
  },
  ja: {
    appCode: /オーセンティケーターコード/u,
    operatorCode: /ワンタイム/u,
    otherSignIn: /ログイン|ログアウト|ログオ/u,
  },
  ko: { appCode: /인증기 코드/u, operatorCode: /일회용/u },
  zh_Hans: {
    appCode: /验证器代码/u,
    operatorCode: /一次性/u,
    otherSignIn: /注销|登出|登陆|登入/u,
    otherPasskey: /安全密钥|通行金钥/u,
  },
  zh_Hant: { appCode: /驗證器代碼/u, operatorCode: /一次性/u, otherSignIn: /註銷/u },
};

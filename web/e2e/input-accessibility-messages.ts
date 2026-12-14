import type { MessageKey } from "../src/presentation/types";

// Handwritten accessible-label and guidance expectations, independent of the browser renderer.
const samples: Record<"en" | "lv" | "ar", Readonly<Record<string, string>>> = {
  en: {
    "field.principal.issuer.label": "Sign-in provider",
    "field.principal.issuer.hint": "The sign-in provider for this account.",
    "field.principal.subject.label": "Sign-in ID",
    "field.principal.subject.hint": "The account identifier from the sign-in provider.",
    "diagnostic.PRINCIPAL_FORMAT":
      "Use a canonical HTTPS issuer and a valid subject for the sign-in identity kind.",
    "diagnostic.TEXT_REQUIRED": "A non-blank value is required.",
    "diagnostic.PAYMENT_EXCEEDS_PAYABLE": "The paid total cannot exceed the payable amount.",
    "field.caseReference.label": "Case reference",
    "field.caseReference.hint":
      "Your own reference for this case, for example CLM-2026-0001. It cannot be changed later.",
    "label.existingCaseSelectionHint": "Choose an existing case by its reference or ID.",
    "group.registration.hint": "Choose which details to change.",
    "group.decision.hint": "Choose which details to change.",
    "group.payment.hint": "Choose which details to change.",
  },
  lv: {
    "field.principal.issuer.label": "Pierakstīšanās nodrošinātājs",
    "field.principal.issuer.hint": "Šī konta pierakstīšanās nodrošinātājs.",
    "field.principal.subject.label": "Pierakstīšanās ID",
    "field.principal.subject.hint":
      "Pierakstīšanās nodrošinātāja izmantotais konta identifikators.",
    "diagnostic.PRINCIPAL_FORMAT":
      "Izmantojiet kanonisku HTTPS izdevēju un pierakstīšanās identitātes veidam derīgu subjektu.",
    "diagnostic.TEXT_REQUIRED": "Nepieciešama netukša vērtība.",
    "diagnostic.PAYMENT_EXCEEDS_PAYABLE":
      "Samaksātā kopsumma nedrīkst pārsniegt izmaksājamo summu.",
    "field.caseReference.label": "Lietas atsauce",
    "field.caseReference.hint":
      "Jūsu atsauce šai lietai, piemēram, CLM-2026-0001. Vēlāk to nevar mainīt.",
    "label.existingCaseSelectionHint": "Izvēlieties esošu lietu pēc tās atsauces vai ID.",
    "group.registration.hint": "Izvēlieties maināmo informāciju.",
    "group.decision.hint": "Izvēlieties maināmo informāciju.",
    "group.payment.hint": "Izvēlieties maināmo informāciju.",
  },
  ar: {
    "field.principal.issuer.label": "موفر تسجيل الدخول",
    "field.principal.issuer.hint": "موفر تسجيل الدخول لهذا الحساب.",
    "field.principal.subject.label": "معرّف تسجيل الدخول",
    "field.principal.subject.hint": "معرّف الحساب لدى موفر تسجيل الدخول.",
    "diagnostic.PRINCIPAL_FORMAT":
      "استخدم جهة إصدار HTTPS معيارية ومعرّف موضوع صالحًا لنوع هوية تسجيل الدخول.",
    "diagnostic.TEXT_REQUIRED": "يجب إدخال قيمة غير فارغة.",
    "diagnostic.PAYMENT_EXCEEDS_PAYABLE": "لا يجوز أن يتجاوز إجمالي المدفوع المبلغ المستحق.",
    "field.caseReference.label": "مرجع الملف",
    "field.caseReference.hint": "مرجعك لهذا الملف، مثل CLM-2026-0001. لا يمكن تغييره لاحقًا.",
    "label.existingCaseSelectionHint": "اختر ملفًا موجودًا باستخدام مرجعه أو معرّفه.",
    "group.registration.hint": "اختر التفاصيل التي تريد تغييرها.",
    "group.decision.hint": "اختر التفاصيل التي تريد تغييرها.",
    "group.payment.hint": "اختر التفاصيل التي تريد تغييرها.",
  },
};
export const inputMessage = (language: keyof typeof samples, key: MessageKey): string => {
  const sample = samples[language][key];
  if (sample === undefined) {
    throw new Error("An independent accessible-message sample is required.");
  }
  return sample;
};

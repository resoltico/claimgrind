const identities = new WeakMap<object, number>();
let issued = 0;

/** Tells later whether an answer is still the same one, without keeping the answer itself. */
export const objectIdentity = (value: object): number => {
  const known = identities.get(value);
  if (known !== undefined) {
    return known;
  }
  issued += 1;
  identities.set(value, issued);
  return issued;
};

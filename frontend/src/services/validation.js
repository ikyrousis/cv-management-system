// One email rule for every form in the app, so client pages cannot drift apart. It matches
// the shape the API accepts: a local part, one @, and a domain that contains at least one dot
// with a lettered TLD - "abc" and "123@q" fail, "ada@example.com" passes.
export const EMAIL_PATTERN = /^[a-zA-Z0-9._%+-]+@[a-zA-Z0-9.-]+\.[a-zA-Z]{2,}$/;

export const isEmailLike = (value) => EMAIL_PATTERN.test((value ?? '').trim());

// The inline message a field shows when the typed value fails the rule above. Login renders
// this itself (the form sets noValidate), so the browser bubble is never the interface.
export const EMAIL_FIELD_MESSAGE = 'Enter a valid email address.';

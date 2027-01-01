// One email rule for every form in the app, so client pages cannot drift apart. It matches
// the shape the API accepts: a local part, one @, and a domain that contains at least one dot
// with a lettered TLD - "abc" and "123@q" fail, "ada@example.com" passes.
export const EMAIL_PATTERN = /^[a-zA-Z0-9._%+-]+@[a-zA-Z0-9.-]+\.[a-zA-Z]{2,}$/;

export const isEmailLike = (value) => EMAIL_PATTERN.test((value ?? '').trim());

// The inline message a field shows when the typed value fails the rule above. The account pages render
// this themselves (their forms set noValidate), so the browser bubble is never the interface.
export const EMAIL_FIELD_MESSAGE = 'Enter a valid email address.';

// Mirrors the API (Validation/AuthLimits.cs). Checked here as well, because a refused attempt would
// spend one of the few that an address has.
const PASSWORD_MIN_LENGTH = 12;
const PASSWORD_MAX_LENGTH = 128;

export const PASSWORD_HINT = `${PASSWORD_MIN_LENGTH} to ${PASSWORD_MAX_LENGTH} characters`;

// What is wrong with a new password typed twice, per field; empty strings when nothing is.
export const checkNewPassword = (password, repeated) => {
  if (password.length < PASSWORD_MIN_LENGTH || password.length > PASSWORD_MAX_LENGTH) {
    return { password: `Use ${PASSWORD_HINT}.`, repeated: '' };
  }

  // The API counts a password of spaces as none at all.
  if (!password.trim()) {
    return { password: 'Use more than spaces.', repeated: '' };
  }

  return { password: '', repeated: password === repeated ? '' : 'The passwords do not match.' };
};

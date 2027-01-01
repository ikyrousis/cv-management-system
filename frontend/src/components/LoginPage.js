import React, { useState } from 'react';
import { Link, useLocation, useNavigate } from 'react-router-dom';
import { AccountCard, AccountField } from 'components/AccountCard';
import { authAPI, setSession } from 'services/api';
import { accountFailureMessage, UNREACHABLE } from 'services/messages';
import { isEmailLike, EMAIL_FIELD_MESSAGE } from 'services/validation';

const REJECTED = 'Email or password is incorrect.';

function LoginPage() {
  const [email, setEmail] = useState('');
  const [password, setPassword] = useState('');
  const [error, setError] = useState('');
  const [emailError, setEmailError] = useState('');
  const [passwordError, setPasswordError] = useState('');
  const [submitting, setSubmitting] = useState(false);
  const navigate = useNavigate();
  const { state } = useLocation();

  const handleSubmit = async (event) => {
    event.preventDefault();
    setError('');
    setEmailError('');
    setPasswordError('');

    // The shape checks run here, inline, before anything is sent - the form sets noValidate
    // so the browser bubble never takes over a field. Both run on the trimmed value, and the
    // trimmed address is what goes on the wire.
    const trimmedEmail = email.trim();
    if (!isEmailLike(trimmedEmail)) {
      setEmailError(EMAIL_FIELD_MESSAGE);
      return;
    }
    if (password === '') {
      setPasswordError('Enter your password.');
      return;
    }

    setSubmitting(true);

    try {
      // The blind-index seam normalizes the address (trim, case-insensitive), so the client
      // sends it trimmed; the password is sent exactly as typed, because spaces are legitimate
      // password characters.
      const response = await authAPI.login(trimmedEmail, password);
      setSession(response.data);
      navigate('/candidates');
    } catch (err) {
      // Three outcomes, three messages: the shape check above catches malformed addresses
      // before any request, an unreachable server reads one line, and a rejected attempt
      // another. A 400 and a 401 share that last line on purpose - the API answers unknown
      // address, wrong password, unverified and deactivated with the same bare 401, and the
      // page adds no more detail than that; nothing from err.response.data or err.message is
      // ever rendered.
      setError(accountFailureMessage(err, { 400: REJECTED, 401: REJECTED, 503: UNREACHABLE }, 'Login failed. Please try again.'));
    } finally {
      setSubmitting(false);
    }
  };

  return (
    <AccountCard
      title="Sign in"
      notice={state?.passwordChanged && !error ? 'Password changed. Sign in with the new password.' : ''}
      error={error}
    >
      <form onSubmit={handleSubmit} noValidate>
        <AccountField
          id="email"
          label="Email"
          type="email"
          value={email}
          onChange={(value) => {
            setEmail(value);
            setEmailError('');
          }}
          error={emailError}
          autoFocus
        />
        <AccountField
          id="password"
          label="Password"
          type="password"
          value={password}
          onChange={(value) => {
            setPassword(value);
            setPasswordError('');
          }}
          error={passwordError}
        />
        <button type="submit" className="btn btn-primary w-100" disabled={submitting}>
          {submitting ? 'Signing in...' : 'Sign in'}
        </button>
      </form>
      {/* Always shown: offering one of them after a failed login would say why it failed. */}
      <ul className="list-unstyled mt-4 mb-0">
        <li><Link to="/register">Create an account</Link></li>
        <li><Link to="/forgot-password">Forgot your password?</Link></li>
        <li><Link to="/resend-verification">Resend the verification email</Link></li>
      </ul>
    </AccountCard>
  );
}

export default LoginPage;

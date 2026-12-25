import React, { useState } from 'react';
import { useNavigate } from 'react-router-dom';
import { authAPI, setSession } from 'services/api';
import { isEmailLike, EMAIL_FIELD_MESSAGE } from 'services/validation';

function LoginPage() {
  const [email, setEmail] = useState('');
  const [password, setPassword] = useState('');
  const [error, setError] = useState('');
  const [emailError, setEmailError] = useState('');
  const [passwordError, setPasswordError] = useState('');
  const [submitting, setSubmitting] = useState(false);
  const navigate = useNavigate();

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
      const status = err.response?.status;

      if (status === undefined || status === 502 || status === 503 || status === 504) {
        setError("Can't reach the server. Try again in a moment.");
      } else if (status === 400 || status === 401) {
        setError('Email or password is incorrect.');
      } else if (status === 429) {
        setError('Too many attempts. Wait a few minutes and try again.');
      } else {
        setError('Login failed. Please try again.');
      }
    } finally {
      setSubmitting(false);
    }
  };

  return (
    <div className="row justify-content-center">
      <div className="col-md-5">
        <div className="card mt-5">
          <div className="card-body">
            <h3 className="card-title mb-4">Sign in</h3>
            {error && <div className="alert alert-danger">{error}</div>}
            <form onSubmit={handleSubmit} noValidate>
              <div className="mb-3">
                <label htmlFor="email" className="form-label">Email</label>
                <input
                  id="email"
                  type="email"
                  className={`form-control${emailError ? ' is-invalid' : ''}`}
                  value={email}
                  onChange={(event) => {
                    setEmail(event.target.value);
                    setEmailError('');
                  }}
                  autoFocus
                  required
                  aria-invalid={emailError ? 'true' : undefined}
                />
                {emailError && <div className="invalid-feedback d-block">{emailError}</div>}
              </div>
              <div className="mb-3">
                <label htmlFor="password" className="form-label">Password</label>
                <input
                  id="password"
                  type="password"
                  className={`form-control${passwordError ? ' is-invalid' : ''}`}
                  value={password}
                  onChange={(event) => {
                    setPassword(event.target.value);
                    setPasswordError('');
                  }}
                  required
                  aria-invalid={passwordError ? 'true' : undefined}
                />
                {passwordError && <div className="invalid-feedback d-block">{passwordError}</div>}
              </div>
              <button type="submit" className="btn btn-primary w-100" disabled={submitting}>
                {submitting ? 'Signing in...' : 'Sign in'}
              </button>
            </form>
          </div>
        </div>
      </div>
    </div>
  );
}

export default LoginPage;

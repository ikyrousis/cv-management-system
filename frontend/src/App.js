import React from 'react';
import { BrowserRouter as Router, Routes, Route, Link, Navigate, useNavigate } from 'react-router-dom';
import 'bootstrap/dist/css/bootstrap.min.css';
import CandidatesList from 'components/CandidatesList';
import CandidateForm from 'components/CandidateForm';
import DegreesList from 'components/DegreesList';
import DegreeForm from 'components/DegreeForm';
import LoginPage from 'components/LoginPage';
import RegisterPage from 'components/RegisterPage';
import VerifyEmailPage from 'components/VerifyEmailPage';
import ResetPasswordPage from 'components/ResetPasswordPage';
import { ForgotPasswordPage, ResendVerificationPage } from 'components/EmailRequestPage';
import { hasToken, clearSession, resumeSession, authAPI } from 'services/api';
import './App.css';

// The token lives in memory, and the app attempts one silent refresh on every load, so this
// check is honest: without a usable session, the API answers 401 for everything. The guard
// sends the visitor to the login page instead of letting every page fail the same way.
function RequireAuth({ children }) {
  if (!hasToken()) {
    return <Navigate to="/login" replace />;
  }

  return children;
}

function App() {
  // The refresh credential is an HttpOnly cookie this script cannot inspect, so a fresh load
  // cannot know whether a session exists: the routes wait for the one silent refresh
  // resumeSession performs, and a refusal is simply "no session".
  const [authReady, setAuthReady] = React.useState(() => hasToken());

  React.useEffect(() => {
    if (authReady) {
      return;
    }

    let cancelled = false;

    resumeSession().finally(() => {
      if (!cancelled) {
        setAuthReady(true);
      }
    });

    return () => {
      cancelled = true;
    };
  }, [authReady]);

  return (
    <Router>
      <div className="App">
        <Navbar />

        <div className="container mt-4">
          {authReady ? (
            <Routes>
              <Route path="/login" element={<LoginPage />} />
              <Route path="/register" element={<RegisterPage />} />
              <Route path="/resend-verification" element={<ResendVerificationPage />} />
              <Route path="/forgot-password" element={<ForgotPasswordPage />} />
              {/* The links in the mails lead to these two (Email:VerificationUrl and Email:ResetUrl). */}
              <Route path="/verify-email" element={<VerifyEmailPage />} />
              <Route path="/reset-password" element={<ResetPasswordPage />} />
              <Route path="/" element={<RequireAuth><Home /></RequireAuth>} />
              <Route path="/candidates" element={<RequireAuth><CandidatesList /></RequireAuth>} />
              <Route path="/candidates/new" element={<RequireAuth><CandidateForm /></RequireAuth>} />
              <Route path="/candidates/edit/:id" element={<RequireAuth><CandidateForm /></RequireAuth>} />
              <Route path="/degrees" element={<RequireAuth><DegreesList /></RequireAuth>} />
              <Route path="/degrees/new" element={<RequireAuth><DegreeForm /></RequireAuth>} />
              <Route path="/degrees/edit/:id" element={<RequireAuth><DegreeForm /></RequireAuth>} />
            </Routes>
          ) : (
            <p className="text-center mt-5">Restoring session...</p>
          )}
        </div>
      </div>
    </Router>
  );
}

const LOGOUT_FAILURE_MESSAGE = 'Sign-out did not complete. Check your connection and try again.';

function Navbar() {
  const navigate = useNavigate();
  const authenticated = hasToken();
  const [logoutError, setLogoutError] = React.useState('');
  const [loggingOut, setLoggingOut] = React.useState(false);

  const handleLogout = async () => {
    // Clear any previous attempt's message before trying again.
    setLogoutError('');
    setLoggingOut(true);

    // Logout is a server-side revocation: the API burns the credential behind the cookie, so
    // nothing can rotate it again; the clearing response drops the cookie in the browser too.
    // If that call fails, the sign-out has NOT completed: the HttpOnly cookie is out of
    // script's reach, so a reload would silently sign the user back in. The session and the
    // route therefore stay put, and the fixed message below is the whole report - nothing
    // from the error object is rendered.
    try {
      await authAPI.logout();
    } catch {
      // A refused refresh has already ended the session in services/api.js, which redirects.
      if (hasToken()) {
        setLogoutError(LOGOUT_FAILURE_MESSAGE);
      }
      return;
    } finally {
      // The navbar outlives the sign-out, so the button has to work again after the next login.
      setLoggingOut(false);
    }

    clearSession();
    navigate('/login');
  };

  return (
    <nav className="navbar navbar-expand-lg navbar-dark bg-primary">
      <div className="container">
        <Link className="navbar-brand" to="/">
          CV Management System
        </Link>
        <div className="navbar-nav">
          {authenticated && (
            <>
              <Link className="nav-link" to="/candidates">
                Candidates
              </Link>
              <Link className="nav-link" to="/degrees">
                Degrees
              </Link>
              <button
                type="button"
                className="btn btn-link nav-link"
                onClick={handleLogout}
                disabled={loggingOut}
              >
                Logout
              </button>
            </>
          )}
          {logoutError && (
            <span className="navbar-text text-warning ms-3">{logoutError}</span>
          )}
        </div>
      </div>
    </nav>
  );
}

function Home() {
  return (
    <div className="row">
      <div className="col-md-12">
        <h1>Welcome to CV Management System</h1>
        <p className="lead">
          This application allows you to manage candidates and their degrees.
        </p>
        <div className="row mt-4">
          <div className="col-md-6">
            <div className="card">
              <div className="card-body">
                <h5 className="card-title">Manage Candidates</h5>
                <p className="card-text">
                  Add, edit, and delete candidates. Upload and manage their CVs.
                </p>
                <Link to="/candidates" className="btn btn-primary">
                  View Candidates
                </Link>
              </div>
            </div>
          </div>
          <div className="col-md-6">
            <div className="card">
              <div className="card-body">
                <h5 className="card-title">Manage Degrees</h5>
                <p className="card-text">
                  Add, edit, and delete degree types. Clean up unused degrees.
                </p>
                <Link to="/degrees" className="btn btn-primary">
                  View Degrees
                </Link>
              </div>
            </div>
          </div>
        </div>
      </div>
    </div>
  );
}

export default App;

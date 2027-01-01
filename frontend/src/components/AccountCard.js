import React from 'react';

// The frame and the field that the login page and the other account pages share.
export function AccountCard({ title, error, notice, children }) {
  return (
    <div className="row justify-content-center">
      <div className="col-md-5">
        <div className="card mt-5">
          <div className="card-body">
            <h3 className="card-title mb-4">{title}</h3>
            {notice && <div className="alert alert-success" role="status">{notice}</div>}
            {error && <div className="alert alert-danger" role="alert">{error}</div>}
            {children}
          </div>
        </div>
      </div>
    </div>
  );
}

export function AccountField({ id, label, error, hint, onChange, ...input }) {
  return (
    <div className="mb-3">
      <label htmlFor={id} className="form-label">{label}</label>
      <input
        id={id}
        className={`form-control${error ? ' is-invalid' : ''}`}
        onChange={(event) => onChange(event.target.value)}
        required
        aria-invalid={error ? 'true' : undefined}
        aria-describedby={error ? `${id}-error` : undefined}
        {...input}
      />
      {error && <div id={`${id}-error`} className="invalid-feedback d-block">{error}</div>}
      {hint && !error && <div className="form-text">{hint}</div>}
    </div>
  );
}

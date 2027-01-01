import React from 'react';

// Takes the place of a list that did not load. Whether it is empty is not known then, and rows from an
// earlier load may belong to another page.
function LoadFailure({ message, onRetry }) {
  return (
    <div className="alert alert-danger d-flex justify-content-between align-items-center" role="alert">
      <span>{message}</span>
      <button type="button" className="btn btn-outline-danger btn-sm" onClick={onRetry}>
        Try again
      </button>
    </div>
  );
}

export default LoadFailure;

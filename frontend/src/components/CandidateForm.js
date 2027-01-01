import React, { useState, useEffect, useCallback } from 'react';
import { useNavigate, useParams } from 'react-router-dom';
import { candidatesAPI, degreesAPI } from 'services/api';
import { failureMessage } from 'services/messages';
import { isEmailLike } from 'services/validation';

function CandidateForm() {
  const navigate = useNavigate();
  const { id } = useParams();
  const isEdit = Boolean(id);
  // Set once a new candidate is saved. The form stays open if its CV was not uploaded, and sending it
  // again must change that candidate, not create a second one.
  const [savedId, setSavedId] = useState(null);
  const existingId = id ?? savedId;

  const [formData, setFormData] = useState({
    firstName: '',
    lastName: '',
    email: '',
    mobile: '',
    degreeId: ''
  });
  const [degrees, setDegrees] = useState([]);
  const [cvFile, setCvFile] = useState(null);
  const [loading, setLoading] = useState(false);
  const [error, setError] = useState('');
  const [success, setSuccess] = useState('');

  const fetchDegrees = useCallback(async () => {
    try {
      const result = await degreesAPI.getAllComplete();
      setDegrees(result.data);
    } catch (err) {
      setError(failureMessage(err, 'Failed to fetch degrees'));
    }
  }, []);

  const fetchCandidate = useCallback(async () => {
    try {
      const response = await candidatesAPI.getById(id);
      const candidate = response.data;
      setFormData({
        firstName: candidate.firstName,
        lastName: candidate.lastName,
        email: candidate.email,
        mobile: candidate.mobile || '',
        degreeId: candidate.degreeId || ''
      });
    } catch (err) {
      setError(failureMessage(err, 'Failed to fetch candidate'));
    }
  }, [id]);

  useEffect(() => {
    fetchDegrees();
    if (isEdit) {
      fetchCandidate();
    }
  }, [isEdit, fetchDegrees, fetchCandidate]);

  const handleInputChange = (e) => {
    const { name, value } = e.target;
    setFormData(prev => ({
      ...prev,
      [name]: value
    }));
  };

  const handleFileChange = (e) => {
    setCvFile(e.target.files[0]);
  };

  // Trimming on blur means the browser checks, this form's checks and the API all see the same value.
  const handleBlur = (e) => {
    const { name, value } = e.target;

    if (typeof value === 'string' && value !== value.trim()) {
      setFormData(prev => ({
        ...prev,
        [name]: value.trim()
      }));
    }
  };

  const validateForm = () => {
    if (!formData.firstName.trim()) {
      setError('First name is required');
      return false;
    }
    if (!formData.lastName.trim()) {
      setError('Last name is required');
      return false;
    }
    if (!formData.email.trim()) {
      setError('Email is required');
      return false;
    }
    if (!isEmailLike(formData.email)) {
      setError('Please enter a valid email address (emailname@domain.com)');
      return false;
    }
    if (formData.mobile && !/^\d{10}$/.test(formData.mobile)) {
      setError('Mobile must be exactly 10 digits');
      return false;
    }
    return true;
  };

  const handleSubmit = async (e) => {
    e.preventDefault();
    setError('');
    setSuccess('');

    if (!validateForm()) {
      return;
    }

    try {
      setLoading(true);
      
      const candidateData = {
        ...formData,
        degreeId: formData.degreeId ? parseInt(formData.degreeId) : null
      };

      let candidateId = existingId;
      let saved = 'Candidate updated successfully';
      if (existingId) {
        await candidatesAPI.update(existingId, candidateData);
      } else {
        const response = await candidatesAPI.create(candidateData);
        candidateId = response.data.id;
        setSavedId(candidateId);
        saved = 'Candidate created successfully';
      }

      if (cvFile) {
        try {
          await candidatesAPI.uploadCV(candidateId, cvFile);
          saved += ' and CV uploaded';
        } catch (cvErr) {
          // Stays here, with the file still chosen, so that the message can be read and acted on.
          setError(failureMessage(cvErr, 'Candidate saved, but the CV was not uploaded'));
          return;
        }
      }

      setSuccess(saved);
      setTimeout(() => {
        navigate('/candidates');
      }, 1500);

    } catch (err) {
      setError(failureMessage(err, existingId ? 'Failed to update candidate' : 'Failed to create candidate'));
    } finally {
      setLoading(false);
    }
  };

  return (
    <div>
      <h2>{existingId ? 'Edit Candidate' : 'Add New Candidate'}</h2>

      {error && (
        <div className="alert alert-danger" role="alert">
          {error}
        </div>
      )}

      {success && (
        <div className="alert alert-success" role="alert">
          {success}
        </div>
      )}

      <form onSubmit={handleSubmit}>
        <div className="row">
          <div className="col-md-6">
            <div className="mb-3">
              <label htmlFor="firstName" className="form-label">First Name *</label>
              <input
                type="text"
                className="form-control"
                id="firstName"
                name="firstName"
                value={formData.firstName}
                onChange={handleInputChange}
                onBlur={handleBlur}
                required
                maxLength="50"
              />
            </div>
          </div>
          <div className="col-md-6">
            <div className="mb-3">
              <label htmlFor="lastName" className="form-label">Last Name *</label>
              <input
                type="text"
                className="form-control"
                id="lastName"
                name="lastName"
                value={formData.lastName}
                onChange={handleInputChange}
                onBlur={handleBlur}
                required
                maxLength="50"
              />
            </div>
          </div>
        </div>

        <div className="mb-3">
          <label htmlFor="email" className="form-label">Email *</label>
          <input
            type="email"
            className="form-control"
            id="email"
            name="email"
            value={formData.email}
            onChange={handleInputChange}
            onBlur={handleBlur}
            pattern="[a-zA-Z0-9._\%\+\-]+@[a-zA-Z0-9.\-]+\.[a-zA-Z]{2,}"
            placeholder="example@domain.com"
            required
            maxLength="100"
          />
          <div className="form-text">Enter a valid email address (emailname@domain.com)</div>
        </div>

        <div className="mb-3">
          <label htmlFor="mobile" className="form-label">Mobile (10 digits)</label>
          <input
            type="text"
            className="form-control"
            id="mobile"
            name="mobile"
            value={formData.mobile}
            onChange={handleInputChange}
            onBlur={handleBlur}
            pattern="\d{10}"
            placeholder="1234567890"
            maxLength="15"
          />
          <div className="form-text">Enter exactly 10 digits (optional)</div>
        </div>

        <div className="mb-3">
          <label htmlFor="degreeId" className="form-label">Degree</label>
          <select
            className="form-select"
            id="degreeId"
            name="degreeId"
            value={formData.degreeId}
            onChange={handleInputChange}
          >
            <option value="">Select a degree (optional)</option>
            {degrees.map(degree => (
              <option key={degree.id} value={degree.id}>
                {degree.name}
              </option>
            ))}
          </select>
        </div>

        <div className="mb-3">
          <label htmlFor="cvFile" className="form-label">CV File</label>
          <input
            type="file"
            className="form-control"
            id="cvFile"
            onChange={handleFileChange}
            accept=".pdf,.doc,.docx"
          />
          <div className="form-text">Upload PDF or Word document</div>
        </div>

        <div className="d-flex gap-2">
          <button
            type="submit"
            className="btn btn-primary"
            disabled={loading}
          >
            {loading ? 'Saving...' : (existingId ? 'Update Candidate' : 'Create Candidate')}
          </button>
          <button
            type="button"
            className="btn btn-secondary"
            onClick={() => navigate('/candidates')}
          >
            Cancel
          </button>
        </div>
      </form>
    </div>
  );
}

export default CandidateForm;

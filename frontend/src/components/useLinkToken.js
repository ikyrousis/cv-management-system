import { useEffect, useState } from 'react';
import { useNavigate, useSearchParams } from 'react-router-dom';

// The secret token of a mail link. It is read once and taken out of the address, so that it stays in
// neither the address bar nor this history entry. A reload therefore needs the link again.
export function useLinkToken() {
  const [params] = useSearchParams();
  const navigate = useNavigate();
  const [token] = useState(() => params.get('token') ?? '');
  const inAddress = params.has('token');

  useEffect(() => {
    if (inAddress) {
      navigate({ search: '' }, { replace: true });
    }
  }, [inAddress, navigate]);

  return token;
}

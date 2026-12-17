const API = import.meta.env.VITE_API_URL;

export const endpoints = {
  createPayment: `${API}/api/payments/create`,
  payment: (id: string) => `${API}/api/payments/${id}`,
  unknown: '/api/reports/monthly',
  logo: '/assets/logo.svg',
};

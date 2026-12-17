import axios from 'axios';
import { endpoints } from './endpoints';

const base = import.meta.env.VITE_API_URL;
export const api = axios.create({ baseURL: base });

export const createOrder = (body: unknown) => api.post<{ id: string }>('/api/orders', body);
export const loadOrder = (id: string) => api.get(endpoints.order(id));
// fetch('/api/commented-out') — закомментировано, не вызов
export const health = () => fetch(`${base}/api/health`, { method: 'HEAD' });
export const rates = () => fetch('https://partner.example.com/v1/rates');

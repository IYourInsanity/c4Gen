import express from 'express';
import ordersRouter from './routes/orders';

const app = express();
const api = express.Router();

api.get('/health', (_req, res) => res.send('ok'));

app.use('/api', api);
app.use('/api/orders', ordersRouter);
app.listen(3000);

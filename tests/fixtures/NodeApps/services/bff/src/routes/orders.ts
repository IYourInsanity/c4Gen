import { Router } from 'express';
import axios from 'axios';

const router = Router();

router.get('/', async (_req, res) => {
  const items = await axios.get('http://catalog-api:8080/api/catalog/items');
  res.json(items.data);
});
router.post('/', (_req, res) => res.status(201).end());
router.get('/:id', (req, res) => res.json({ id: req.params.id }));

export default router;

export default {
  catalog: {
    input: './openapi/catalog.yaml',
    output: { target: './src/catalog-client.ts', client: 'axios' },
  },
};

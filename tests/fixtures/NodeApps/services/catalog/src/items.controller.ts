import { Controller, Delete, Get, Param, Post } from '@nestjs/common';

@Controller('catalog/items')
export class ItemsController {
  @Get()
  list() { return []; }

  @Post()
  create() { return {}; }

  @Get(':id')
  one(@Param('id') id: string) { return { id }; }

  @Delete(':id')
  remove(@Param('id') id: string) { return { id }; }
}

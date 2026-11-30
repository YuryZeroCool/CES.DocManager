import React, { memo, useMemo } from 'react';
import { useSelector } from 'react-redux';
import { Stack, Table } from '@mantine/core';

import { RootState } from 'redux/reducers/combineReducers';
import { INotesState, VehicleReportRow } from 'types/MesTypes';
import classes from '../ActsListTable/styles.module.css';

const round2 = (value: number): number => +value.toFixed(2);

const createEmptyTotals = (): Omit<VehicleReportRow, 'carNumber'> => ({
  waterCount: 0,
  cleaning100: 0,
  cleaning150: 0,
  cleaning200: 0,
  cleaning300: 0,
  installationHours: 0,
  mileageCount: 0,
});

function VehicleReportTable() {
  const { vehicleReportList } = useSelector<RootState, INotesState>(
    (state) => state.mes,
  );

  const totals = useMemo(() => vehicleReportList.reduce(
    (acc, row) => ({
      waterCount: round2(acc.waterCount + row.waterCount),
      cleaning100: round2(acc.cleaning100 + row.cleaning100),
      cleaning150: round2(acc.cleaning150 + row.cleaning150),
      cleaning200: round2(acc.cleaning200 + row.cleaning200),
      cleaning300: round2(acc.cleaning300 + row.cleaning300),
      installationHours: round2(acc.installationHours + row.installationHours),
      mileageCount: round2(acc.mileageCount + row.mileageCount),
    }),
    createEmptyTotals(),
  ), [vehicleReportList]);

  if (vehicleReportList.length === 0) {
    return null;
  }

  return (
    <Stack w="100%" gap={15} mt={20} mb={20}>
      <Table
        striped
        highlightOnHover
        withTableBorder
        withColumnBorders
        withRowBorders
        classNames={{
          th: classes.tableHeadCell,
          td: classes.tableBodyCell,
          thead: classes.thead,
        }}
      >
        <Table.Thead>
          <Table.Tr>
            <Table.Th>№</Table.Th>
            <Table.Th>Номер машины</Table.Th>
            <Table.Th>Заправка воды, м³</Table.Th>
            <Table.Th>Прочистка до Ø 100 мм, м.п.</Table.Th>
            <Table.Th>Прочистка до Ø 150 мм, м.п.</Table.Th>
            <Table.Th>Прочистка до Ø 200 мм, м.п.</Table.Th>
            <Table.Th>Прочистка до Ø 300 мм, м.п.</Table.Th>
            <Table.Th>Работа установки, маш/час</Table.Th>
            <Table.Th>Пробег, км</Table.Th>
          </Table.Tr>
        </Table.Thead>
        <Table.Tbody>
          {vehicleReportList.map((row, index) => (
            <Table.Tr key={row.carNumber}>
              <Table.Td align="center">{index + 1}</Table.Td>
              <Table.Td align="center">{row.carNumber}</Table.Td>
              <Table.Td align="center">{row.waterCount}</Table.Td>
              <Table.Td align="center">{row.cleaning100}</Table.Td>
              <Table.Td align="center">{row.cleaning150}</Table.Td>
              <Table.Td align="center">{row.cleaning200}</Table.Td>
              <Table.Td align="center">{row.cleaning300}</Table.Td>
              <Table.Td align="center">{row.installationHours}</Table.Td>
              <Table.Td align="center">{row.mileageCount}</Table.Td>
            </Table.Tr>
          ))}
          <Table.Tr>
            <Table.Td fw={900} align="center" colSpan={2}>ИТОГО</Table.Td>
            <Table.Td fw={900} align="center">{totals.waterCount}</Table.Td>
            <Table.Td fw={900} align="center">{totals.cleaning100}</Table.Td>
            <Table.Td fw={900} align="center">{totals.cleaning150}</Table.Td>
            <Table.Td fw={900} align="center">{totals.cleaning200}</Table.Td>
            <Table.Td fw={900} align="center">{totals.cleaning300}</Table.Td>
            <Table.Td fw={900} align="center">{totals.installationHours}</Table.Td>
            <Table.Td fw={900} align="center">{totals.mileageCount}</Table.Td>
          </Table.Tr>
        </Table.Tbody>
      </Table>
    </Stack>
  );
}

export default memo(VehicleReportTable);

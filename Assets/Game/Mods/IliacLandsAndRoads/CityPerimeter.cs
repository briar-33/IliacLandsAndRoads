using System.Collections.Generic;
using DaggerfallConnect;
using DaggerfallConnect.Arena2;
using DaggerfallWorkshop.Utility;
using UnityEngine;

namespace IliacLandsAndRoads
{
    internal static class CityPerimeter
    {
        internal static List<Vector2> ReadGates(DFBlock[] blocks, int width)
        {
            var gates = new List<Vector2>();
            for (int index = 0; index < blocks.Length; index++)
            {
                var block = blocks[index].RmbBlock;
                float blockSize = BlocksFile.RMBDimension;
                var origin = new Vector2(index % width * blockSize, -(index / width) * blockSize);
                if (block.Misc3dObjectRecords != null)
                {
                    foreach (var model in block.Misc3dObjectRecords)
                        AddGate(gates, model.ModelIdNum, origin + new Vector2(model.XPos, -model.ZPos));
                }

                if (block.SubRecords == null)
                    continue;
                foreach (var record in block.SubRecords)
                {
                    if (record.Exterior.Block3dObjectRecords == null)
                        continue;

                    var angle = Quaternion.Euler(0, -record.YRotation / BlocksFile.RotationDivisor, 0);
                    var anchor = origin + new Vector2(record.XPos, record.ZPos);
                    foreach (var model in record.Exterior.Block3dObjectRecords)
                    {
                        Vector3 offset = angle * new Vector3(model.XPos, 0, model.ZPos);
                        AddGate(gates, model.ModelIdNum, anchor + new Vector2(offset.x, -offset.z));
                    }
                }
            }

            return gates;
        }


        static void AddGate(List<Vector2> gates, uint id, Vector2 position)
        {
            if ((id == RMBLayout.CityGateOpenModelID || id == RMBLayout.CityGateClosedModelID) &&
                !gates.Contains(position))
                gates.Add(position);
        }
    }
}
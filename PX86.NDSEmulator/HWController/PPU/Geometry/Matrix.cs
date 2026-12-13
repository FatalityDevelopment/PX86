namespace PX86.NDSEmulator.HWController
{
    public sealed partial class Geometry
    {
        private readonly int[] projection = new int[16], position = new int[16], direction = new int[16], texture = new int[16];
        private readonly int[] projectionStack = new int[16], positionStack = new int[32 * 16], directionStack = new int[32 * 16], textureStack = new int[16];
        private readonly int[] operand = new int[16], product = new int[16], clip = new int[16];
        private int matrixMode, projectionStackPointer, positionStackPointer, textureStackPointer;

        private static void Identity(int[] matrix)
        {
            Array.Clear(matrix);
            matrix[0] = matrix[5] = matrix[10] = matrix[15] = 4096;
        }

        private void ResetMatrices()
        {
            matrixMode = projectionStackPointer = positionStackPointer = textureStackPointer = 0;
            Identity(projection); Identity(position); Identity(direction); Identity(texture);
            Array.Clear(projectionStack); Array.Clear(positionStack); Array.Clear(directionStack); Array.Clear(textureStack);
            Multiply(position, projection, clip);
        }

        private static void Multiply(int[] left, int[] right, int[] result)
        {
            for (int row = 0; row < 16; row += 4)
                for (int col = 0; col < 4; col++)
                    result[row + col] = unchecked((int)(((long)left[row] * right[col]
                        + (long)left[row + 1] * right[col + 4] + (long)left[row + 2] * right[col + 8]
                        + (long)left[row + 3] * right[col + 12]) >> 12));
        }

        private void ApplyMatrix(bool load, bool directional)
        {
            int[] selected = matrixMode == 0 ? projection : matrixMode == 3 ? texture : position;
            if (load) Array.Copy(operand, selected, 16);
            else
            {
                Multiply(operand, selected, product);
                Array.Copy(product, selected, 16);
            }
            if (matrixMode == 2 && directional)
            {
                if (load) Array.Copy(operand, direction, 16);
                else
                {
                    Multiply(operand, direction, product);
                    Array.Copy(product, direction, 16);
                }
            }
            if (matrixMode != 3) Multiply(position, projection, clip);
        }

        private void StoreMatrix(int slot)
        {
            if (matrixMode == 0) Array.Copy(projection, projectionStack, 16);
            else if (matrixMode == 3) Array.Copy(texture, textureStack, 16);
            else
            {
                if (slot == 31) matrixError = true;
                Array.Copy(position, 0, positionStack, slot * 16, 16);
                Array.Copy(direction, 0, directionStack, slot * 16, 16);
            }
        }

        private void RestoreMatrix(int slot)
        {
            if (matrixMode == 0) Array.Copy(projectionStack, projection, 16);
            else if (matrixMode == 3) Array.Copy(textureStack, texture, 16);
            else
            {
                if (slot == 31) matrixError = true;
                Array.Copy(positionStack, slot * 16, position, 0, 16);
                Array.Copy(directionStack, slot * 16, direction, 0, 16);
            }
            if (matrixMode != 3) Multiply(position, projection, clip);
        }

        private void PushMatrix()
        {
            if (matrixMode == 0)
            {
                if (projectionStackPointer != 0) matrixError = true;
                else { StoreMatrix(0); projectionStackPointer = 1; }
            }
            else if (matrixMode == 3)
            {
                if (textureStackPointer != 0) matrixError = true;
                else { StoreMatrix(0); textureStackPointer = 1; }
            }
            else
            {
                StoreMatrix(positionStackPointer);
                positionStackPointer = (positionStackPointer + 1) & 31;
                if (positionStackPointer == 31) matrixError = true;
            }
        }

        private void PopMatrix(int amount)
        {
            if (matrixMode == 0)
            {
                if (projectionStackPointer == 0) matrixError = true;
                else { projectionStackPointer = 0; RestoreMatrix(0); }
            }
            else if (matrixMode == 3)
            {
                if (textureStackPointer == 0) matrixError = true;
                else { textureStackPointer = 0; RestoreMatrix(0); }
            }
            else
            {
                int slot = positionStackPointer - amount;
                if (slot < 0 || slot >= 31) matrixError = true;
                positionStackPointer = slot & 31;
                RestoreMatrix(positionStackPointer);
            }
        }
    }
}
